"""Compare full-frame and SAHI tiled CPU detections on one explicit test split."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import platform
import re
import statistics
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from time import perf_counter

from ovl_edge.spec import sha256_file

MATCH_IOU = 0.5
MERGE_IOU = 0.5
SMALL_AREA_PX2 = 1024


@dataclass(frozen=True)
class Box:
    class_id: int
    xyxy_px: tuple[float, float, float, float]
    confidence: float | None = None

    @property
    def small(self):
        x1, y1, x2, y2 = self.xyxy_px
        return (x2 - x1) * (y2 - y1) < SMALL_AREA_PX2


def validate_box(box, width, height, classes, source):
    x1, y1, x2, y2 = box.xyxy_px
    if box.class_id not in classes:
        raise ValueError(f"{source}: unknown class ID {box.class_id}")
    if not (0 <= x1 < x2 <= width and 0 <= y1 < y2 <= height):
        raise ValueError(f"{source}: invalid box {box.xyxy_px} for {width}×{height}")
    if box.confidence is not None and not 0 <= box.confidence <= 1:
        raise ValueError(f"{source}: invalid confidence {box.confidence}")
    return box


def read_yolo_labels(path, width, height, classes):
    boxes = []
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if not line.strip():
            continue
        source = f"{path}:{number}"
        fields = line.split()
        if len(fields) != 5 or not re.fullmatch(r"[0-9]+", fields[0]):
            raise ValueError(f"{source}: expected class cx cy width height")
        cx, cy, w, h = map(float, fields[1:])
        left, top, right, bottom = cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2
        # Allow only floating-point noise from the normalized center/size conversion.
        if not (-1e-12 <= left < right <= 1 + 1e-12 and -1e-12 <= top < bottom <= 1 + 1e-12):
            raise ValueError(f"{source}: invalid normalized YOLO box")
        xyxy = (max(0, left) * width, max(0, top) * height,
                min(1, right) * width, min(1, bottom) * height)
        boxes.append(validate_box(Box(int(fields[0]), xyxy), width, height, classes, source))
    return boxes


def split_names(split_bytes):
    names = split_bytes.decode("utf-8-sig").splitlines()
    if not names or any(
        not name or name != name.strip() or re.search(r'[\\/:*?"<>|\x00-\x1f]', name)
        or Path(name).suffix.lower() != ".png"
        for name in names
    ):
        raise ValueError("--list must contain one PNG basename per line")
    if len({name.casefold() for name in names}) != len(names):
        raise ValueError("--list contains duplicate image names")
    return names


def tile_spec(value):
    try:
        size, overlap = value.split(":")
        size, overlap = int(size), float(overlap)
        if size > 0 and 0 <= overlap < 1:
            return size, overlap
    except ValueError:
        pass
    raise argparse.ArgumentTypeError("expected pixels:overlap with pixels > 0 and 0 <= overlap < 1")


def tile_name(spec):
    size, overlap = spec
    return f"tile_{size}:{overlap}"


def slice_options(spec):
    size, overlap = spec
    return dict(slice_height=size, slice_width=size, overlap_height_ratio=overlap,
                overlap_width_ratio=overlap, auto_slice_resolution=False)


def internal_seams(slices, width, height):
    return {
        "x": sorted({x for left, _, right, _ in slices for x in (left, right) if 0 < x < width}),
        "y": sorted({y for _, top, _, bottom in slices for y in (top, bottom) if 0 < y < height}),
    }


def crosses_seam(box, seams):
    x1, y1, x2, y2 = box.xyxy_px
    return any(x1 < x < x2 for x in seams["x"]) or any(y1 < y < y2 for y in seams["y"])


def match_boxes(truth, predictions):
    """Return one-to-one matches and leftover predictions covering an already matched truth."""
    import numpy as np

    from ovl_edge.postprocess import box_iou_one_to_many

    coords = np.array([prediction.xyxy_px for prediction in predictions], dtype=float).reshape(-1, 4)
    candidates = []
    for gt_index, box in enumerate(truth):
        ious = box_iou_one_to_many(np.array(box.xyxy_px), coords)
        candidates.extend(
            (float(ious[index]), gt_index, index)
            for index, prediction in enumerate(predictions)
            if prediction.class_id == box.class_id and ious[index] >= MATCH_IOU
        )

    matches = {}
    used_predictions = set()
    for _, gt_index, pred_index in sorted(candidates, key=lambda item: (-item[0], item[1], item[2])):
        if gt_index not in matches and pred_index not in used_predictions:
            matches[gt_index] = pred_index
            used_predictions.add(pred_index)
    duplicates = {index for _, gt_index, index in candidates
                  if gt_index in matches and index not in used_predictions}
    return matches, duplicates


def recall_counts(truth_count, matched):
    return {"truth": truth_count, "matched": matched, "missed": truth_count - matched,
            "recall": matched / truth_count if truth_count else None}


def latency_summary(milliseconds):
    if not milliseconds:
        return {"median": None, "p95": None}
    ordered = sorted(milliseconds)
    return {"median": statistics.median(ordered), "p95": ordered[math.ceil(0.95 * len(ordered)) - 1]}


def summarize(frames, strategies):
    summaries = {}
    for strategy in strategies:
        truth_count = small_count = matched = small_matched = duplicates = false_positives = 0
        corner_error = center_error = 0.0
        elapsed = []
        bins = {name: {"all": [0, 0, 0], "small": [0, 0, 0]} for name in ("boundary", "interior")}
        for frame in frames:
            truth = frame["truth"]
            result = frame["results"][strategy]
            predictions = result["predictions"]
            matches = result["matches"]
            truth_count += len(truth)
            small_count += sum(box.small for box in truth)
            matched += len(matches)
            small_matched += sum(truth[index].small for index in matches)
            duplicates += len(result["duplicates"])
            false_positives += len(predictions) - len(matches)
            elapsed.append(result["elapsed_ms"])
            for gt_index, pred_index in matches.items():
                errors = [pred - actual for pred, actual in
                          zip(predictions[pred_index].xyxy_px, truth[gt_index].xyxy_px)]
                corner_error += sum(map(abs, errors)) / 4
                center_error += (abs(errors[0] + errors[2]) + abs(errors[1] + errors[3])) / 4

            if strategy in frame["seams"]:
                full_matches = frame["results"]["full"]["matches"]
                for i, box in enumerate(truth):
                    region = "boundary" if crosses_seam(box, frame["seams"][strategy]) else "interior"
                    for size in ("all", "small") if box.small else ("all",):
                        counts = bins[region][size]
                        counts[0] += 1
                        counts[1] += i in matches
                        counts[2] += i in full_matches

        report = {
            "all": recall_counts(truth_count, matched),
            "small": recall_counts(small_count, small_matched),
            "false_positives": false_positives,
            "post_merge_duplicates_in_false_positives": duplicates,
            "mean_absolute_corner_error_px": corner_error / matched if matched else None,
            "mean_absolute_center_error_px": center_error / matched if matched else None,
            "elapsed_ms": latency_summary(elapsed),
        }
        if strategy != "full":
            report["paired_regions"] = {
                region: {size: {"tile": recall_counts(total, tile),
                                "full": recall_counts(total, full)}
                         for size, (total, tile, full) in sizes.items()}
                for region, sizes in bins.items()
            }
        summaries[strategy] = report
    return summaries


def serialize_frames(frames):
    for frame in frames:
        yield {
            **frame,
            "truth": [asdict(box) for box in frame["truth"]],
            "results": {
                strategy: {**result, "predictions": [asdict(box) for box in result["predictions"]]}
                for strategy, result in frame["results"].items()
            },
        }


def run(args):
    if args.weights.drive.startswith(("\\", "//")):
        raise ValueError("--weights must be a local .pt file")
    weights = args.weights.resolve(strict=True)
    if (weights.suffix != ".pt" or weights.drive.startswith(("\\", "//"))
            or not weights.is_file()):
        raise ValueError("--weights must be a local .pt file")
    if not re.fullmatch(r"[0-9a-fA-F]{64}", args.weights_sha256):
        raise ValueError("--weights-sha256 must be a 64-character hexadecimal SHA-256")
    weights_sha256 = sha256_file(weights)
    if weights_sha256 != args.weights_sha256.lower():
        raise ValueError("weights SHA-256 does not match")
    list_bytes = args.list.read_bytes()
    names = split_names(list_bytes)
    inputs = [(args.images / name, args.labels / Path(name).with_suffix(".txt")) for name in names]
    for image, label in inputs:
        for path in (image, label):
            if not path.is_file():
                raise ValueError(f"missing explicit test input: {path}")
    if args.out.exists() or not args.out.parent.is_dir():
        raise ValueError("--out must be a fresh path in an existing directory")

    config_root = os.environ.get("YOLO_CONFIG_DIR")
    if not config_root or not (Path(config_root) / "Ultralytics" / "settings.json").is_file():
        raise ValueError("set YOLO_CONFIG_DIR to the prepared benchmark settings directory")

    os.environ["YOLO_OFFLINE"] = "true"
    os.environ["YOLO_AUTOINSTALL"] = "false"
    import cv2
    import numpy as np
    import PIL
    import sahi
    import torch
    import ultralytics
    from PIL import Image
    from sahi.models.ultralytics import UltralyticsDetectionModel
    from sahi.predict import get_prediction, get_sliced_prediction
    from sahi.slicing import get_slice_bboxes
    from ultralytics.utils import USER_CONFIG_DIR

    if sahi.__version__ != "0.14.2":
        raise ValueError(f"expected SAHI 0.14.2, found {sahi.__version__}")
    detector = UltralyticsDetectionModel(
        model_path=str(weights), confidence_threshold=args.confidence, device="cpu", image_size=args.imgsz,
    )
    if detector.model.task != "detect":
        raise ValueError("expected axis-aligned Ultralytics detection weights")
    classes = detector.model.names
    tiles = {tile_name(spec): slice_options(spec) for spec in args.tile}
    strategies = ["full", *tiles]

    def predict(image, strategy):
        if strategy == "full":
            return get_prediction(image, detector, verbose=0)
        return get_sliced_prediction(
            image, detector, **tiles[strategy], perform_standard_pred=False, batch_size=1,
            postprocess_type="NMS", postprocess_match_metric="IOU",
            postprocess_match_threshold=MERGE_IOU, verbose=0,
        )

    def open_png(path):
        return Image.open(path, formats=["PNG"])

    with open_png(inputs[0][0]) as first:
        warmup_shape = (first.height, first.width, 3)
    for strategy in strategies:
        predict(np.zeros(warmup_shape, dtype=np.uint8), strategy)

    frames = []
    for index, (image_path, label_path) in enumerate(inputs):
        results = {}
        offset = index % len(strategies)
        for strategy in strategies[offset:] + strategies[:offset]:
            start = perf_counter()
            with open_png(image_path) as source:
                image = np.asarray(source.convert("RGB"))
            result = predict(image, strategy)
            elapsed_ms = (perf_counter() - start) * 1000
            height, width = image.shape[:2]
            predictions = [
                validate_box(
                    Box(item.category.id, tuple(map(float, item.bbox.to_xyxy())), float(item.score.value)),
                    width, height, classes, f"{image_path.name} {strategy}",
                )
                for item in result.object_prediction_list
            ]
            results[strategy] = {"elapsed_ms": elapsed_ms, "predictions": predictions}
        truth = read_yolo_labels(label_path, width, height, classes)
        seams = {}
        for strategy, options in tiles.items():
            slices = get_slice_bboxes(image_height=height, image_width=width, **options)
            seams[strategy] = internal_seams(slices, width, height)
        for result in results.values():
            matches, duplicates = match_boxes(truth, result["predictions"])
            result.update(matches=matches, duplicates=sorted(duplicates))
        frames.append({"image": image_path.name, "width": width, "height": height,
                       "truth": truth, "seams": seams, "results": results})
        if (index + 1) % 10 == 0 or index + 1 == len(inputs):
            print(f"{index + 1}/{len(inputs)} images", file=sys.stderr, flush=True)

    report = {
        "weights": str(weights),
        "weights_sha256": weights_sha256,
        "list": str(args.list.resolve()),
        "list_sha256": hashlib.sha256(list_bytes).hexdigest(),
        "images": str(args.images.resolve()),
        "labels": str(args.labels.resolve()),
        "versions": {"python": platform.python_version(), "sahi": sahi.__version__,
                     "ultralytics": ultralytics.__version__, "torch": str(torch.__version__),
                     "opencv": cv2.__version__, "numpy": np.__version__, "pillow": PIL.__version__},
        "runtime": {"python": sys.executable, "sahi_module": sahi.__file__,
                    "ultralytics_module": ultralytics.__file__, "ultralytics_config": str(USER_CONFIG_DIR),
                    "device": "cpu", "torch_threads": torch.get_num_threads(),
                    "offline": True, "autoinstall": False, "filesystem_cache": "not controlled"},
        "settings": {"imgsz": args.imgsz, "confidence": args.confidence, "tiles": tiles,
                     "tile_merge": {"type": "NMS", "metric": "IOU", "threshold": MERGE_IOU,
                                    "class_agnostic": False, "batch_size": 1, "full_pass": False},
                     "model_nms_iou": detector.model.predictor.args.iou,
                     "model_max_detections": detector.model.predictor.args.max_det,
                     "match_iou_at_least": MATCH_IOU, "small_area_px2_below": SMALL_AREA_PX2,
                     "timing": "PNG read and RGB decode through prediction and merge, per strategy",
                     "warmups_per_strategy_excluded": 1, "warmup_shape": warmup_shape,
                     "p95": "nearest rank", "order": "rotated once per image"},
        "classes": classes,
        "summary": summarize(frames, strategies),
        "frames": list(serialize_frames(frames)),
    }
    encoded = json.dumps(report, allow_nan=False, ensure_ascii=False, separators=(",", ":"))
    with args.out.open("x", encoding="utf-8", newline="\n") as output:
        output.write(encoded + "\n")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("images", "labels", "list", "weights", "out"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    parser.add_argument("--weights-sha256", required=True)
    parser.add_argument("--imgsz", type=int, required=True)
    parser.add_argument("--confidence", type=float, required=True)
    parser.add_argument("--tile", action="append", type=tile_spec, required=True)
    args = parser.parse_args(argv)
    if args.imgsz <= 0 or not 0 < args.confidence <= 1:
        parser.error("expected imgsz > 0 and 0 < confidence <= 1")
    if len(set(args.tile)) != len(args.tile):
        parser.error("tile settings must be unique")
    try:
        run(args)
    except (OSError, ValueError) as error:
        parser.exit(2, f"{parser.prog}: {error}\n")


if __name__ == "__main__":
    main()
