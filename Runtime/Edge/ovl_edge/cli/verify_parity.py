"""M1 parity check: Ultralytics .pt / Ultralytics .onnx / shared host pipeline + ORT.

Pairs (thresholds are fixed here before running and recorded in the report):
  A  ultralytics_pt   vs ultralytics_onnx  -> export fidelity
  B  ultralytics_onnx vs ours_ort_cpu      -> host pre/post-processing fidelity
  C  ultralytics_pt   vs ours_ort_cpu      -> end to end
  D  ours_ort_cpu     vs ours_ort_cuda     -> provider difference (only with --cuda, TF32 off)
  A_rect (informational, not gated): ultralytics_pt with Model.predict's default
  rect=True vs ours_ort_cpu. Shows how much the minimum-padding input of the .pt
  path differs from the fixed 640x640 contract; it is reported, not passed/failed.
All gated references run with rect=False so every path sees the same fixed
letterbox input. The first M1 run (2026-11-20) used rect=True for the .pt
reference and a single-gain box restore; both failures are kept in its report.

Use --opencv-cpu for a standalone offline C comparison against OpenCV DNN.
This mode requires an explicit image list and an existing YOLO_CONFIG_DIR.

    python -m ovl_edge.cli.verify_parity --model-dir /out/model --images /data/images --out /out/m1_parity.json
"""

from __future__ import annotations

import argparse
import json
import os
import platform
import sys
from pathlib import Path

import cv2
import numpy as np

from ovl_edge.matching import compare
from ovl_edge.postprocess import Detections
from ovl_edge.runners import Detector, OpenCvDnnRunner, OrtRunner, UltralyticsReference
from ovl_edge.spec import ModelSpec, sha256_file

# Fixed before the first run. B and D must agree almost exactly because the same
# ONNX file and the same pre/post arithmetic are used. A and C allow for
# Ultralytics' .pt path using rectangular (minimum) padding instead of a fixed
# 640x640 letterbox, which changes the network input slightly.
TOLERANCES = {
    "A": {"match_iou": 0.5, "min_match_rate": 0.95, "max_score_diff": 0.05, "min_iou": 0.90},
    "B": {"match_iou": 0.5, "min_match_rate": 1.0, "max_score_diff": 1e-3, "min_iou": 0.999},
    "C": {"match_iou": 0.5, "min_match_rate": 0.95, "max_score_diff": 0.05, "min_iou": 0.90},
    "D": {"match_iou": 0.5, "min_match_rate": 0.98, "max_score_diff": 5e-3, "min_iou": 0.995},
}
IMAGE_SUFFIXES = {".jpg", ".jpeg", ".png", ".bmp"}
NEAR_THRESHOLD = 0.05


def _synthetic_cases() -> list[tuple[str, np.ndarray]]:
    # Empty-detection case and a strongly non-square frame.
    flat = np.full((480, 640, 3), 128, np.uint8)
    wide = np.zeros((200, 1000, 3), np.uint8)
    cv2.randu(wide, 0, 255)
    return [("synthetic/flat_gray_480x640", flat), ("synthetic/noise_200x1000", wide)]


def _evaluate(pair: str, rows: list[dict]) -> dict:
    tol = TOLERANCES[pair]
    total_a = sum(r["count_a"] for r in rows)
    total_b = sum(r["count_b"] for r in rows)
    matched = sum(r["matched"] for r in rows)
    denom = max(total_a, total_b)
    match_rate = 1.0 if denom == 0 else matched / denom
    score_diffs = [r["max_score_diff"] for r in rows if r["max_score_diff"] is not None]
    ious = [r["min_iou"] for r in rows if r["min_iou"] is not None]
    worst_score = max(score_diffs) if score_diffs else 0.0
    worst_iou = min(ious) if ious else 1.0
    passed = match_rate >= tol["min_match_rate"] and worst_score <= tol["max_score_diff"] and worst_iou >= tol["min_iou"]
    return {
        "tolerance": tol,
        "detections_a": total_a,
        "detections_b": total_b,
        "matched": matched,
        "match_rate": round(match_rate, 6),
        "worst_score_diff": worst_score,
        "worst_matched_iou": worst_iou,
        "images_with_count_mismatch": sum(1 for r in rows if r["count_a"] != r["count_b"]),
        "passed": bool(passed),
    }


def _local_path(value: str, *, must_exist: bool = True) -> Path:
    if not value or "://" in value or value.startswith(("//", "\\\\")):
        raise SystemExit(f"Expected a local path: {value}")
    try:
        path = Path(value).resolve(strict=must_exist)
    except OSError as error:
        raise SystemExit(f"Cannot resolve local path: {value}") from error
    if path.drive.startswith("\\\\"):
        raise SystemExit(f"Expected a local path: {value}")
    return path


def _opencv_inputs(args: argparse.Namespace, parser: argparse.ArgumentParser) -> tuple[Path, list[Path], Path]:
    if args.cuda or not args.list or args.limit < 0:
        parser.error("--opencv-cpu requires --list, a nonnegative --limit, and CPU only")
    output_path = _local_path(args.out, must_exist=False)
    if output_path.exists() or Path(args.out).is_symlink():
        parser.error("--opencv-cpu requires a new --out file")
    if not output_path.parent.is_dir():
        parser.error("--opencv-cpu requires an existing output directory")
    config = os.environ.get("YOLO_CONFIG_DIR", "")
    if not Path(config).is_absolute():
        parser.error("--opencv-cpu requires an absolute YOLO_CONFIG_DIR")
    config_dir = _local_path(config)
    if not config_dir.is_dir():
        parser.error("--opencv-cpu requires an existing YOLO_CONFIG_DIR directory")

    images_dir = _local_path(args.images)
    list_path = _local_path(args.list)
    names = list_path.read_text(encoding="utf-8-sig").splitlines()
    names = [name.strip() for name in names if name.strip()]
    if (
        not names
        or len(set(name.casefold() for name in names)) != len(names)
        or any(Path(name).name != name or Path(name).suffix.lower() not in IMAGE_SUFFIXES for name in names)
    ):
        parser.error("--list must contain unique image filenames")
    paths = [images_dir / name for name in names]
    for path in paths:
        if path.resolve().parent != images_dir or not path.is_file():
            parser.error(f"--list image must be a file inside --images: {path.name}")
    os.environ["YOLO_CONFIG_DIR"] = str(config_dir)
    os.environ["YOLO_OFFLINE"] = "true"
    os.environ["YOLO_AUTOINSTALL"] = "false"
    return _local_path(args.model_dir), paths, output_path


def _near_threshold_score(detections: Detections, threshold: float) -> float | None:
    if len(detections):
        score = float(detections.scores.max())
        if abs(score - threshold) <= NEAR_THRESHOLD + np.finfo(np.float32).eps:
            return score
    return None


def _compare_opencv_cpu(
    ref_pt: UltralyticsReference, ours_cpu: Detector, cases: list[tuple[str, np.ndarray]], threshold: float,
) -> tuple[dict, list[dict]]:
    floor = max(0.0, float(np.nextafter(np.float32(threshold - NEAR_THRESHOLD), np.float32(-np.inf))))
    per_image = []
    for name, image in cases:
        d_pt = ref_pt.detect(image)
        d_cpu, _ = ours_cpu.detect(image)
        result = compare(d_pt, d_cpu, TOLERANCES["C"]["match_iou"]).to_dict()
        # Probe only the empty side. The original detections still define the comparison.
        probe_pt = d_pt if len(d_pt) else ref_pt.detect(image, conf=floor)
        probe_cpu = d_cpu if len(d_cpu) else ours_cpu.detect(image, conf=floor)[0]
        per_image.append({
            "image": name,
            "shape_hw": list(image.shape[:2]),
            "C": result,
            "presence_flip": bool(len(d_pt)) != bool(len(d_cpu)),
            "near_threshold_top_score_a": _near_threshold_score(probe_pt, threshold),
            "near_threshold_top_score_b": _near_threshold_score(probe_cpu, threshold),
        })
    rows = [row["C"] for row in per_image]
    summary = _evaluate("C", rows)
    summary.update({
        "worst_corner_diff_px": max((r["max_corner_diff_px"] for r in rows if r["max_corner_diff_px"] is not None), default=None),
        "images_with_presence_flip": sum(row["presence_flip"] for row in per_image),
        "images_with_near_threshold_top_score_a": sum(row["near_threshold_top_score_a"] is not None for row in per_image),
        "images_with_near_threshold_top_score_b": sum(row["near_threshold_top_score_b"] is not None for row in per_image),
    })
    return summary, per_image


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model-dir", required=True)
    parser.add_argument("--images", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--limit", type=int, default=0)
    parser.add_argument("--list", default="", help="split file naming the images to use")
    parser.add_argument("--cuda", action="store_true", help="also run ORT CUDA and compare (pair D)")
    parser.add_argument("--opencv-cpu", action="store_true", help="compare PyTorch and OpenCV DNN ONNX offline on CPU (pair C)")
    args = parser.parse_args(argv)

    if args.opencv_cpu:
        model_dir, image_paths, output_path = _opencv_inputs(args, parser)
    else:
        model_dir = Path(args.model_dir)
    spec_path = model_dir / "model_spec.json"
    if args.opencv_cpu and (spec_path.resolve().parent != model_dir or not spec_path.is_file()):
        parser.error("--opencv-cpu requires a local model_spec.json inside --model-dir")
    spec = ModelSpec.load(spec_path)
    onnx_path = model_dir / spec.onnx_file
    pt_path = model_dir / spec.source_weights
    if args.opencv_cpu and (
        spec.input_dtype != "float32"
        or any(
            path.name != name or path.suffix.lower() != suffix
            or path.resolve().parent != model_dir or not path.is_file()
            for path, name, suffix in [(onnx_path, spec.onnx_file, ".onnx"), (pt_path, spec.source_weights, ".pt")]
        )
    ):
        parser.error("--opencv-cpu requires FP32 ONNX and PT files named in --model-dir/model_spec.json")
    if sha256_file(onnx_path) != spec.onnx_sha256 or sha256_file(pt_path) != spec.source_sha256:
        raise SystemExit("Model files do not match model_spec.json hashes")

    if not args.opencv_cpu and args.list:
        from ovl_edge.splits import read_list

        image_paths = read_list(args.images, args.list)
    elif not args.opencv_cpu:
        image_paths = sorted(p for p in Path(args.images).iterdir() if p.suffix.lower() in IMAGE_SUFFIXES)
    if args.limit:
        image_paths = image_paths[: args.limit]
    cases: list[tuple[str, np.ndarray]] = []
    for path in image_paths:
        image = cv2.imread(str(path), cv2.IMREAD_COLOR)
        if image is None:
            raise SystemExit(f"Cannot decode {path}")
        cases.append((path.name, image))
    if args.opencv_cpu:
        cv2.setRNGSeed(0)
    synthetic_cases = _synthetic_cases()
    cases.extend(synthetic_cases)

    if args.opencv_cpu:
        ours_cpu = Detector(spec, OpenCvDnnRunner(str(onnx_path)))
        ref_pt = UltralyticsReference(str(pt_path), spec, device="cpu", rect=False)
        import ultralytics

        threshold = float(spec.nms["conf"])
        summary_c, per_image = _compare_opencv_cpu(ref_pt, ours_cpu, cases, threshold)
        report = {
            "check": "H03 PyTorch->OpenCV DNN ONNX CPU parity",
            "model_spec": json.loads(spec_path.read_text(encoding="utf-8")),
            "model_spec_sha256": sha256_file(spec_path),
            "images_dir": str(args.images),
            "image_list": str(args.list),
            "image_list_sha256": sha256_file(args.list),
            "image_count": len(image_paths),
            "synthetic_cases": [name for name, _ in synthetic_cases],
            "non_square_images": sum(1 for _, im in cases if im.shape[0] != im.shape[1]),
            "runtime": {
                "python": platform.python_version(),
                "ultralytics": ultralytics.__version__,
                "opencv": cv2.__version__,
                "a": ref_pt.name,
                "b": ours_cpu.runner.name,
            },
            "confidence_threshold": threshold,
            "near_threshold_band": NEAR_THRESHOLD,
            "summary": {"C": summary_c},
            "passed": summary_c["passed"],
            "per_image": per_image,
        }
        with output_path.open("x", encoding="utf-8") as handle:
            handle.write(json.dumps(report, indent=2, ensure_ascii=False) + "\n")
        print(json.dumps({"passed": report["passed"], "summary": report["summary"]}, indent=2))
        return 0 if report["passed"] else 1

    ref_pt = UltralyticsReference(str(pt_path), spec, device="cpu", rect=False)
    ref_pt_rect = UltralyticsReference(str(pt_path), spec, device="cpu", rect=True)
    ref_onnx = UltralyticsReference(str(onnx_path), spec, device="cpu", rect=False)
    ours_cpu = Detector(spec, OrtRunner(str(onnx_path), "cpu"))
    ours_cuda = Detector(spec, OrtRunner(str(onnx_path), "cuda", use_tf32=False)) if args.cuda else None

    pairs = {"A": [], "B": [], "C": []}
    if ours_cuda:
        pairs["D"] = []
    informational: list[dict] = []
    per_image = []
    for name, image in cases:
        d_pt = ref_pt.detect(image)
        d_onnx = ref_onnx.detect(image)
        d_cpu, _ = ours_cpu.detect(image)
        row = {"image": name, "shape_hw": list(image.shape[:2])}
        for key, (a, b) in {"A": (d_pt, d_onnx), "B": (d_onnx, d_cpu), "C": (d_pt, d_cpu)}.items():
            result = compare(a, b, TOLERANCES[key]["match_iou"]).to_dict()
            pairs[key].append(result)
            row[key] = result
        rect_result = compare(ref_pt_rect.detect(image), d_cpu, 0.5).to_dict()
        informational.append(rect_result)
        row["A_rect"] = rect_result
        if ours_cuda:
            d_cuda, _ = ours_cuda.detect(image)
            result = compare(d_cpu, d_cuda, TOLERANCES["D"]["match_iou"]).to_dict()
            pairs["D"].append(result)
            row["D"] = result
        per_image.append(row)

    import onnxruntime
    import ultralytics

    summary = {key: _evaluate(key, rows) for key, rows in pairs.items()}
    rect_info = _evaluate("A", informational)
    rect_info.pop("passed")
    rect_info.pop("tolerance")
    report = {
        "check": "M1 YOLO->ONNX parity",
        "model_spec": json.loads((model_dir / "model_spec.json").read_text(encoding="utf-8")),
        "images_dir": str(args.images),
        "image_count": len(image_paths),
        "synthetic_cases": [name for name, _ in synthetic_cases],
        "non_square_images": sum(1 for _, im in cases if im.shape[0] != im.shape[1]),
        "runtime": {
            "python": platform.python_version(),
            "onnxruntime": onnxruntime.__version__,
            "ultralytics": ultralytics.__version__,
            "ort_cpu_providers": ours_cpu.runner.active_providers,
            "ort_cuda_providers": ours_cuda.runner.active_providers if ours_cuda else None,
        },
        "summary": summary,
        "informational": {"A_rect": rect_info},
        "passed": all(v["passed"] for v in summary.values()),
        "per_image": per_image,
    }
    Path(args.out).write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps({"passed": report["passed"], "summary": summary, "informational": report["informational"]}, indent=2))
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
