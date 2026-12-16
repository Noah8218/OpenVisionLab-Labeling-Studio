"""Offline Point-SAM inference. Each JSON line frames a packed cloud or a byte mask."""

import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import struct
import sys
import traceback
from types import ModuleType
from zipimport import zipimporter


SOURCE = "Point-SAM-25f4fd9675479f3c951e830771595855ff7ed466"
MANIFEST_SHA = "82271f60354833376d4f31200dbb2d11c9a2a7c87284d094e1c4f3860e0f2dcd"
OPS_SHA = "efd2e4a282a25bf340165c0a7691a0984f0fb007996fcd87e8b5819df769e240"
POINT = struct.Struct("<Iddd")
HEADER_LIMIT = 65536


def checked_bytes(path, expected):
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError(f"Invalid {path.name}")
    return data


def load_model(root):
    if not sys.flags.isolated or Path(sys.prefix).resolve() != (root / "venv").resolve():
        raise RuntimeError("Expected the isolated Point-SAM environment")
    os.environ["HF_HUB_OFFLINE"] = "1"
    pins = json.loads(checked_bytes(root / "manifest.json", MANIFEST_SHA))
    for name in ("source.zip", "model.safetensors"):
        with (root / name).open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != pins[name]:
                raise ValueError(f"Invalid {name}")
    ops = checked_bytes(root / "torch_ops.py", OPS_SHA)

    import torch
    import hydra
    from omegaconf import OmegaConf
    from safetensors.torch import load_model as load_weights

    if not torch.cuda.is_available():
        raise RuntimeError("Point-SAM requires CUDA")
    torch.set_num_threads(4)
    torch.manual_seed(12)
    # Only expose verified code. Keep the runtime folder off sys.path.
    adapter = ModuleType("torch_ops")
    exec(compile(ops, "torch_ops.py", "exec"), adapter.__dict__)
    adapter.install()
    archive = zipimporter(str(root / "source.zip" / SOURCE))
    spec = archive.find_spec("pc_sam")
    package = importlib.util.module_from_spec(spec)
    sys.modules["pc_sam"] = package
    spec.loader.exec_module(package)
    config = archive.get_data(str(Path(SOURCE) / "configs/model/default.yaml"))
    model = hydra.utils.instantiate(OmegaConf.load(io.BytesIO(config)))
    load_weights(model, str(root / "model.safetensors"), strict=True, device="cpu")
    return model.eval().cuda()


def read_request(header, stream):
    for key, width in (("request", 32), ("source", 64), ("digest", 64)):
        if not re.fullmatch(rf"[a-fA-F0-9]{{{width}}}", header[key]):
            raise ValueError(key)
    count, clicks = header["count"], header["clicks"]
    if type(header["v"]) is not int or header["v"] != 1:
        raise ValueError("version")
    if type(count) is not int or not 1024 <= count <= 1_000_000:
        raise ValueError("count")
    if not isinstance(clicks, list) or not 1 <= len(clicks) <= 1024:
        raise ValueError("clicks")
    seen = set()
    for point, sign in clicks:
        if type(point) is not int or not 0 <= point <= 0xffffffff or point in seen or type(sign) is not bool:
            raise ValueError("Invalid point or sign")
        seen.add(point)
    if not clicks[0][1]:
        raise ValueError("Expected a positive initial click")
    body = stream.read(POINT.size * count)
    if len(body) != POINT.size * count or hashlib.sha256(body).hexdigest() != header["digest"].lower():
        raise ValueError("Invalid cloud payload")
    return body, tuple(map(tuple, clicks))


def prepare_cloud(body, clicks):
    import numpy as np
    import torch

    points = np.frombuffer(body, dtype=[("id", "<u4"), ("xyz", "<f8", 3)])
    ids, xyz = points["id"], points["xyz"]
    if len(np.unique(ids)) != len(ids) or not np.isfinite(xyz).all():
        raise ValueError("Invalid point cloud")
    order = ids.argsort()
    targets = [point for point, _ in clicks]
    positions = np.searchsorted(ids[order], targets)
    if (positions >= len(ids)).any() or not np.array_equal(ids[order[positions]], targets):
        raise ValueError("Missing prompt ID")
    centered = xyz - xyz.mean(0)
    radius = np.linalg.norm(centered, axis=1).max()
    if not np.isfinite(radius) or radius <= 0:
        raise ValueError("Invalid radius")
    coords = torch.from_numpy((centered / radius).astype("float32")).unsqueeze(0).cuda()
    return coords, order[positions].tolist()


def select_mask(logits, scores, rows, signs):
    import torch

    if not torch.isfinite(logits).all() or not torch.isfinite(scores).all():
        raise ValueError("Non-finite model output")
    matches = ((logits[0, :, rows] > 0) == signs[0]).all(1)
    if not matches.any():
        return None
    best = int(scores[0].masked_fill(~matches, -torch.inf).argmax())
    return logits[:, best, :].clone()


def replay(cache, clicks, predict):
    # Keep only eight single-channel masks (at most 32 MB of FP32 logits).
    length = len(clicks)
    while length and clicks[:length] not in cache:
        length -= 1
    status, prev = cache[clicks[:length]] if length else ("ok", None)
    for step in range(length + 1, len(clicks) + 1):
        result = predict(step, prev)
        status = "ok"
        if result is None and prev is not None:
            result = predict(step, None)
            status = "retry"
        if result is None:
            return "conflict", None
        prev = result
        cache[clicks[:step]] = status, prev
        if len(cache) > 8:
            del cache[next(iter(cache))]
    return status, prev


def infer(model, cache, coords, rows, clicks):
    import torch

    colors = torch.zeros_like(coords)
    signs = torch.tensor([[sign for _, sign in clicks]], device="cuda", dtype=torch.bool)
    seeds = coords[:, rows, :]

    def predict(step, previous):
        labels = signs[:, :step]
        logits, scores = model.predict_masks(coords, colors, seeds[:, :step], labels, previous,
                                             multimask_output=previous is None)
        if (logits.shape != (1, 3 if previous is None else 1, coords.size(1))
                or scores.shape != logits.shape[:2] or not logits.is_cuda or not scores.is_cuda):
            raise ValueError("Unexpected model output")
        return select_mask(logits, scores, rows[:step], labels)

    with torch.inference_mode():
        status, logits = replay(cache, clicks, predict)
        return status, b"" if logits is None else (logits[0] > 0).cpu().numpy().tobytes()


def respond(output, header, status, mask=b""):
    response = dict(v=1, request=header.get("request"), digest=header.get("digest"),
                    status=status, count=len(mask))
    output.write(json.dumps(response, separators=(",", ":")).encode("ascii") + b"\n")
    output.write(mask)
    output.flush()


def serve(root, stream, output):
    model = identity = None
    cache = {}
    while line := stream.readline(HEADER_LIMIT + 1):
        header = {}
        try:
            if len(line) > HEADER_LIMIT or not line.endswith(b"\n"):
                raise ValueError("Invalid header size")
            header = json.loads(line.decode("ascii"))
            body, clicks = read_request(header, stream)
            key = header["source"].lower(), header["digest"].lower()
            if key != identity:
                cache.clear()
                identity = key
            if model is None:
                model = load_model(root)
            coords, rows = prepare_cloud(body, clicks)
            status, mask = infer(model, cache, coords, rows, clicks)
        except Exception:
            traceback.print_exc()
            respond(output, header if isinstance(header, dict) else {}, "error")
            return 1  # A rejected frame can leave unread binary data.
        respond(output, header, status, mask)
    return 0


def self_test():
    clicks = ((1, True), (3, False), (2, True))
    body = b"".join(POINT.pack(i, i, 0, 0) for i in range(1024))
    header = dict(v=1, request="a" * 32, source="b" * 64,
                  digest=hashlib.sha256(body).hexdigest().upper(), count=1024, clicks=list(clicks))
    assert read_request(header, io.BytesIO(body)) == (body, clicks)
    for bad in ({"clicks": [[0, False]]}, {"clicks": [[1, True], [1, False]]},
                {"count": 1023}, {"digest": "0" * 64}):
        try:
            read_request({**header, **bad}, io.BytesIO(body))
        except ValueError:
            continue
        raise AssertionError("Bad frame accepted")
    calls = []
    cache = {}

    def predict(n, prev):
        calls.append((n, prev))
        return None if prev is not None else n

    assert replay(cache, clicks[:2], predict) == ("retry", 2)
    assert calls == [(1, None), (2, 1), (2, None)]
    assert replay(cache, clicks[:1], predict) == ("ok", 1) and len(calls) == 3
    assert replay(cache, ((1, True), (3, True)), predict) == ("retry", 2)
    assert calls[3:] == [(2, 1), (2, None)]
    assert replay({}, clicks, lambda n, prev: None if n == 2 else n) == ("conflict", None)
    assert replay(cache, tuple((i, True) for i in range(12)), predict) == ("retry", 12)
    assert len(cache) == 8
    print("POINT_SAM_WORKER_SELF_TEST=PASS")


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    else:
        protocol = sys.stdout.buffer
        sys.stdout = sys.stderr
        raise SystemExit(serve(Path(sys.argv[1]).resolve(), sys.stdin.buffer, protocol))
