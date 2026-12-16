#!/usr/bin/env python3
"""Create one reviewable MobileSAM mask from an operator box and correction points."""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
from collections import OrderedDict
from contextlib import contextmanager, nullcontext, redirect_stdout
from pathlib import Path
from typing import Any


class EmptyMask(RuntimeError):
    """No usable foreground was returned for the current prompt."""


def file_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest().upper()


def compact_json(value: dict[str, Any]) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def parse_args(values: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(epilog="Run with --session to read requests from stdin.")
    parser.add_argument("--weights", default="")
    parser.add_argument("--image", default="")
    parser.add_argument("--x", type=int, default=0)
    parser.add_argument("--y", type=int, default=0)
    parser.add_argument("--width", type=int, default=0)
    parser.add_argument("--height", type=int, default=0)
    parser.add_argument(
        "--point",
        action="append",
        default=[],
        help="Repeatable x,y,label point prompt where label is 1 (positive) or 0 (negative).",
    )
    parser.add_argument("--max-polygon-points", type=int, default=96)
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--self-test", action="store_true")
    return parser.parse_args(values)


def self_test() -> int:
    prompt = [10, 20, 40, 60]
    assert prompt[2] > prompt[0] and prompt[3] > prompt[1]
    points = parse_prompt_points(["15,25,1", "35,45,0"])
    assert points == [[15.0, 25.0, 1], [35.0, 45.0, 0]]
    assert len(limit_polygon_points(list(range(200)), 48)) == 48
    assert foreground_area(4) == 4
    assert prompt_window((4096, 256), (1200, 24, 1552, 200), [[880, 24, 0]]) == (864, 0, 1888, 256)
    assert prompt_window((256, 4096), (24, 1200, 200, 1552), []) == (0, 864, 256, 1888)
    assert prompt_window((4096, 256), (1200, 24, 1551, 200), []) is None
    assert prompt_window((4096, 256), (4000, 10, 4096, 256), []) == (3072, 0, 4096, 256)
    assert prompt_window((4096, 256), (0, 0, 10, 30), []) == (0, 0, 1024, 256)
    assert prompt_window((4096, 256), (1200, 24, 1552, 200), [[1888, 50, 1]]) is None
    assert prompt_window((4096, 256), (1200, 24, 1713, 200), []) is None
    assert prompt_window((4096, 256), (4000, 10, 4097, 256), []) is None
    assert prompt_window((1358, 1104), (100, 24, 452, 200), []) is None
    assert prompt_window((1024, 256), (100, 24, 452, 200), []) is None
    try:
        foreground_area(0)
    except EmptyMask:
        pass
    else:
        raise AssertionError("empty mask accepted")
    print(
        compact_json(
            {
                "success": True,
                "mode": "self-test",
                "promptBox": prompt,
                "promptPoints": points,
            }
        )
    )
    return 0


def parse_prompt_points(values: list[str]) -> list[list[float | int]]:
    points: list[list[float | int]] = []
    for value in values:
        parts = value.split(",")
        if len(parts) != 3:
            raise ValueError(f"point prompt must be x,y,label: {value}")
        x, y = float(parts[0]), float(parts[1])
        label = int(parts[2])
        if x < 0 or y < 0 or label not in (0, 1):
            raise ValueError(f"invalid point prompt: {value}")
        points.append([x, y, label])
    return points


def limit_polygon_points(
    points: list[Any], maximum: int, *, mask=None, prompt_points=(), offset=(0, 0),
    prompt_box: tuple[int, int, int, int] | None = None,
) -> list[Any]:
    """Limit the contour while retaining thin ends and bends when possible."""
    maximum = max(16, min(1024, int(maximum)))
    if len(points) <= maximum:
        return points
    uniform = [(index * len(points)) // maximum for index in range(maximum)]
    if prompt_box is not None and not is_elongated_box(prompt_box):
        return [points[index] for index in uniform]
    selected = thin_contour_indices(points, maximum)
    if selected is not None and preserves_contour_pixels(
        points, selected, uniform, mask, prompt_points, offset,
    ):
        return [points[index] for index in selected]
    return [points[index] for index in uniform]


def thin_contour_indices(points: list[Any], maximum: int, *, required_anchors=None) -> list[int] | None:
    if not hasattr(points[0], "__len__"):
        return None

    # Import the geometry workspace only for contours that exceed the vertex cap.
    from heapq import heappop, heappush
    import cv2
    import numpy as np

    try:
        coords = np.asarray(points, dtype=np.float32)
    except (TypeError, ValueError, OverflowError):
        return None
    if coords.shape != (len(points), 2) or not np.isfinite(coords).all():
        return None

    rectangle = cv2.minAreaRect(coords)
    short, long = sorted(rectangle[1])
    if short <= 0 or (required_anchors is None and long < 2 * short) or cv2.contourArea(coords) == 0:
        return None

    corners = cv2.boxPoints(rectangle)
    edges = np.roll(corners, -1, axis=0) - corners
    axis = edges[np.argmax((edges * edges).sum(axis=1))]
    along = coords[:, 0] * axis[0] + coords[:, 1] * axis[1]
    anchors = sorted({
        int(coords[:, 0].argmin()), int(coords[:, 0].argmax()),
        int(coords[:, 1].argmin()), int(coords[:, 1].argmax()),
        int(along.argmin()), int(along.argmax()),
    })
    if required_anchors is not None:
        anchors = sorted(set(anchors).union(required_anchors))
    if len(anchors) > maximum:
        return None
    selected = set(anchors)

    # Traverse each original arc in order, including the arc crossing the start.
    cycle = np.concatenate((coords, coords)).astype(np.float64)
    queue: list[tuple[float, int, int, int]] = []

    def enqueue(start: int, end: int) -> None:
        if end - start <= 1:
            return
        edge = cycle[end] - cycle[start]
        residual = cycle[start + 1:end] - cycle[start]
        length_squared = float(edge @ edge)
        if length_squared > 0:
            projection = np.clip((residual * edge).sum(axis=1) / length_squared, 0, 1)
            residual -= projection[:, None] * edge
        squared_distances = (residual * residual).sum(axis=1)
        farthest = int(squared_distances.argmax())
        error = float(squared_distances[farthest])
        if error > 1e-12:
            heappush(queue, (-error, start, start + 1 + farthest, end))

    for start, end in zip(anchors, anchors[1:] + [anchors[0] + len(points)]):
        enqueue(start, end)
    while queue and len(selected) < maximum:
        _, start, farthest, end = heappop(queue)
        selected.add(farthest % len(points))
        if len(selected) < maximum:
            enqueue(start, farthest)
            enqueue(farthest, end)
    indices = sorted(selected)
    if len(indices) < 3 or cv2.contourArea(coords[indices]) == 0:
        return None
    return indices


def preserves_contour_pixels(points, selected, uniform, mask, prompt_points, offset) -> bool:
    """Check click agreement and pixel deviation from the model's dense contour."""
    import cv2
    import numpy as np

    size = mask.shape[::-1] if mask is not None and len(mask.shape) == 2 else None
    if prompt_points:
        if size is None:
            return False
        clicks = np.asarray(prompt_points, dtype=np.float64)
        local = clicks[:, :2] - offset
        if not (np.isfinite(local).all() and np.all(local >= 0) and np.all(local < size)):
            return False
        x, y = np.rint(local).astype(np.int64).T
        if np.any(x >= size[0]) or np.any(y >= size[1]):
            return False
        expected = clicks[:, 2] == 1
        if (mask[y.tolist(), x.tolist()] != 0).tolist() != expected.tolist():
            return False

    # Round the serialized positions just as the label editor does before filling.
    absolute = np.array([
        [round(float(px) + offset[0], 3), round(float(py) + offset[1], 3)]
        for px, py in points
    ], dtype=np.float32)
    rounded = np.rint(absolute) - np.asarray(offset, dtype=np.float32)
    rounded = np.maximum(rounded, 0) if size is None else np.clip(rounded, 0, np.asarray(size) - 1)
    vertices = rounded.astype(np.int32)
    left, top, width, height = cv2.boundingRect(vertices)
    if width <= 1 or height <= 1:
        return False

    dense = vertices - np.array([left, top], dtype=np.int32)
    reference = np.zeros((height, width), dtype=np.uint8)
    cv2.fillPoly(reference, [dense], 1)
    scratch = np.zeros_like(reference)
    reduced = dense[selected]
    _, _, reduced_width, reduced_height = cv2.boundingRect(reduced)
    if reduced_width <= 1 or reduced_height <= 1:
        return False
    cv2.fillPoly(scratch, [reduced], 1)

    if prompt_points:
        pixel_x, pixel_y = x - left, y - top
        inside = (0 <= pixel_x) & (pixel_x < width) & (0 <= pixel_y) & (pixel_y < height)
        observed = np.zeros(len(clicks), dtype=bool)
        observed[inside] = scratch[pixel_y[inside], pixel_x[inside]] != 0
        if not np.array_equal(observed, expected):
            return False

    # The two binary rasters share a bounding region, so L1 counts differing pixels.
    proposed_error = cv2.norm(reference, scratch, cv2.NORM_L1)
    if proposed_error == 0:
        return True
    scratch.fill(0)
    baseline = dense[uniform]
    _, _, baseline_width, baseline_height = cv2.boundingRect(baseline)
    if baseline_width > 1 and baseline_height > 1 and len(np.unique(baseline, axis=0)) >= 3:
        cv2.fillPoly(scratch, [baseline], 1)
    return proposed_error <= cv2.norm(reference, scratch, cv2.NORM_L1)


def foreground_area(area: int) -> int:
    if area <= 0:
        raise EmptyMask("MobileSAM returned no mask for the prompt box")
    return area


def is_elongated_box(box: tuple[int, int, int, int]) -> bool:
    left, top, right, bottom = box
    short, long = sorted((right - left, bottom - top))
    return short > 0 and long >= 2 * short


def prompt_window(
    size: tuple[int, int],
    box: tuple[int, int, int, int],
    points: list[list[float | int]],
) -> tuple[int, int, int, int] | None:
    """Keep pixel detail around a compact, thin selection on a long image."""
    width, height = size
    left, top, right, bottom = box
    box_width, box_height = right - left, bottom - top
    long_side = max(size)
    if (
        long_side <= 1024
        or long_side < 4 * min(size)
        or not 0 <= left < right <= width
        or not 0 <= top < bottom <= height
        or max(box_width, box_height) > 512
        or not is_elongated_box(box)
    ):
        return None

    window_width = min(width, 1024)
    window_height = min(height, 1024)
    x = max(0, min(width - window_width, (left + right - window_width) // 2))
    y = max(0, min(height - window_height, (top + bottom - window_height) // 2))
    if not all(x <= px < x + window_width and y <= py < y + window_height for px, py, _ in points):
        return None
    return x, y, x + window_width, y + window_height


def read_prompt_crop(
    path: Path,
    box: tuple[int, int, int, int],
    points: list[list[float | int]],
) -> tuple[Any, tuple[int, int], tuple[int, int]] | None:
    """Return a BGR crop, its origin and the full image size."""
    from PIL import Image

    try:
        with Image.open(path) as image:
            size = image.size
            window = prompt_window(size, box, points)
            # These formats have straightforward OpenCV color and orientation semantics.
            if (
                window is None
                or image.format not in ("JPEG", "PNG", "BMP")
                or image.mode not in ("RGB", "L")
                or image.getexif().get(0x0112, 1) != 1
            ):
                return None
            import numpy as np

            rgb = np.asarray(image.crop(window).convert("RGB"))
            return np.ascontiguousarray(rgb[:, :, ::-1]), window[:2], size
    except (OSError, ValueError, Image.DecompressionBombError):
        return None


def inset_box_for_retry(box, points):
    """Inset the box while retaining every inclusion point."""
    left, top, right, bottom = box
    width, height = right - left, bottom - top
    if width < 3 or height < 3 or {label for _, _, label in points} != {0, 1}:
        return None
    positives = [(x, y) for x, y, label in points if label == 1]
    if not all(left <= x < right and top <= y < bottom for x, y in positives):
        return None
    xs, ys = zip(*positives)
    dx, dy = max(1, width // 10), max(1, height // 10)
    inset = [
        min(left + dx, int(min(xs))),
        min(top + dy, int(min(ys))),
        max(right - dx, int(max(xs)) + 1),
        max(bottom - dy, int(max(ys)) + 1),
    ]
    if inset == list(box) or inset[2] - inset[0] <= 1 or inset[3] - inset[1] <= 1:
        return None
    return inset


def editor_contour_metrics(points, size, offset, clicks, box):
    """Measure click hits and spill on the editor's rounded polygon."""
    import cv2
    import numpy as np

    coords = np.asarray(points, dtype=np.float32)
    if not np.isfinite(coords).all():
        return None
    vertices = np.rint(coords) - np.asarray(offset, dtype=np.float32)
    vertices = np.clip(vertices, 0, np.asarray(size) - 1).astype(np.int32)
    if len(np.unique(vertices, axis=0)) < 3:
        return None
    x, y, width, height = cv2.boundingRect(vertices)
    if width <= 1 or height <= 1:
        return None

    origin = np.array([x, y], dtype=np.int32)
    pixels = np.zeros((height, width), dtype=np.uint8)
    cv2.fillPoly(pixels, [vertices - origin], 1)
    local = clicks - origin
    inside = np.all((local >= 0) & (local < (width, height)), axis=1)
    observed = np.zeros(len(clicks), dtype=bool)
    observed[inside] = pixels[local[inside, 1], local[inside, 0]] != 0
    left, top, right, bottom = box
    enclosed = pixels[max(0, top - y):max(0, bottom - y), max(0, left - x):max(0, right - x)]
    inside_count = cv2.countNonZero(enclosed) if enclosed.size else 0
    return observed, cv2.countNonZero(pixels) - inside_count


def restore_prompt_contour(points, baseline, maximum, mask, prompt_points, offset, prompt_box, *, primary_observation=None):
    """Recover click agreement lost when the first contour was simplified."""
    import cv2
    import numpy as np

    maximum = max(16, min(1024, int(maximum)))
    if not prompt_points or len(points) <= maximum or mask is None or len(mask.shape) != 2:
        return None

    height, width = mask.shape
    prompts = np.asarray(prompt_points, dtype=np.float64)
    if prompts.shape != (len(prompt_points), 3) or not np.isfinite(prompts).all():
        return None
    local = prompts[:, :2] - offset
    if (np.any(local < 0) or np.any(local >= (width, height))
            or not np.isin(prompts[:, 2], [0, 1]).all()):
        return None
    clicks = np.rint(local).astype(np.int64)
    if np.any(clicks >= (width, height)):
        return None
    expected = prompts[:, 2] == 1
    if primary_observation is not None and np.array_equal(primary_observation[0], expected):
        return None

    left, top, right, bottom = np.asarray(prompt_box) - (*offset, *offset)
    if not (0 <= left < right <= width and 0 <= top < bottom <= height):
        return None

    def editor_vertices(contour):
        absolute = np.asarray([
            [round(float(x) + offset[0], 3), round(float(y) + offset[1], 3)] for x, y in contour
        ], dtype=np.float32)
        return np.clip(np.rint(absolute) - offset, 0, (width - 1, height - 1)).astype(np.int32)

    primary_vertices = editor_vertices(baseline)
    if primary_observation is None:
        _, _, w, h = cv2.boundingRect(primary_vertices)
        if w * h > 1024 ** 2:
            return None
        absolute = primary_vertices + offset
        primary_observation = editor_contour_metrics(absolute, (width, height), offset, clicks, (left, top, right, bottom))
    if primary_observation is None:
        return None
    missed_clicks = clicks[primary_observation[0] != expected]
    # Keep recovery work bounded even for requests with unusually dense contours.
    if not len(missed_clicks) or len(missed_clicks) * len(points) > 1_000_000:
        return None

    if (mask[clicks[:, 1].tolist(), clicks[:, 0].tolist()] != 0).tolist() != expected.tolist():
        return None
    coords = np.asarray(points, dtype=np.float32)
    if coords.shape != (len(points), 2) or not np.isfinite(coords).all():
        return None
    vertices = editor_vertices(points)
    x, y, w, h = cv2.boundingRect(vertices)
    if w <= 1 or h <= 1 or w * h > 1024 ** 2:
        return None
    origin = np.array([x, y], dtype=np.int32)

    def raster(contour):
        pixels = np.zeros((h, w), dtype=np.uint8)
        cv2.fillPoly(pixels, [contour - origin], 1)
        return pixels

    def agrees(pixels):
        relative = clicks - origin
        inside = np.all((relative >= 0) & (relative < (w, h)), axis=1)
        actual = np.zeros(len(clicks), dtype=bool)
        actual[inside] = pixels[relative[inside, 1], relative[inside, 0]] != 0
        return np.array_equal(actual, expected)

    reference = raster(vertices)
    if not agrees(reference):
        return None

    edges = np.roll(coords, -1, axis=0) - coords
    edge_length_squared = np.sum(edges * edges, axis=1)
    anchors = set()
    for click in missed_clicks:
        relative = click - coords
        projections = np.divide(np.sum(relative * edges, axis=1), edge_length_squared,
                                out=np.zeros(len(coords)), where=edge_length_squared > 0)
        residual = relative - np.clip(projections, 0, 1)[:, None] * edges
        squared_distances = np.sum(residual * residual, axis=1)
        closest = np.isclose(squared_distances, squared_distances.min(), rtol=1e-10, atol=1e-10)
        # The contour can traverse the same segment in both directions.
        if np.count_nonzero(closest) > maximum:
            return None
        starts = np.flatnonzero(closest)
        anchors.update(starts)
        anchors.update((starts + 1) % len(points))
        if len(anchors) > maximum:
            return None

    selected = thin_contour_indices(points, maximum, required_anchors=anchors)
    if selected is None:
        return None
    candidate = raster(vertices[selected])
    if not agrees(candidate):
        return None

    primary = raster(primary_vertices)
    # A contour correction must preserve more of the candidate than it changes.
    if cv2.countNonZero(primary ^ candidate) >= cv2.countNonZero(primary & candidate):
        return None

    def errors(pixels, target):
        return cv2.countNonZero(target & (1 - pixels)), cv2.countNonZero(pixels & (1 - target))

    old_miss, old_extra = errors(primary, reference)
    new_miss, new_extra = errors(candidate, reference)
    if new_miss > old_miss or new_extra > old_extra or new_miss + new_extra >= old_miss + old_extra:
        return None
    inside = candidate[max(0, top - y):max(0, bottom - y), max(0, left - x):max(0, right - x)]
    inside_count = cv2.countNonZero(inside) if inside.size else 0
    if cv2.countNonZero(candidate) - inside_count > primary_observation[1]:
        return None

    # Model pixels outside this region contribute the same error to both contours.
    target = mask[y:y + h, x:x + w] != 0
    if isinstance(target, np.ndarray):
        old_overlap = np.count_nonzero(target & primary)
        shared = target & (candidate != 0)
        new_overlap = np.count_nonzero(shared)
    else:
        import torch

        painted = torch.as_tensor(primary, dtype=torch.bool, device=target.device)
        old_overlap = int(torch.count_nonzero(target & painted).item())
        shared = target & torch.as_tensor(candidate, dtype=torch.bool, device=target.device)
        new_overlap = int(torch.count_nonzero(shared).item())
    if new_overlap < old_overlap or cv2.countNonZero(candidate) - new_overlap > cv2.countNonZero(primary) - old_overlap:
        return None

    # A separate region with width and height of at least two pixels must share model foreground.
    count, labels, stats, _ = cv2.connectedComponentsWithStats(candidate, connectivity=4)
    large = np.flatnonzero((stats[1:, cv2.CC_STAT_WIDTH] >= 2) & (stats[1:, cv2.CC_STAT_HEIGHT] >= 2)) + 1
    if large.size and (count != 2 or new_overlap == 0):
        if isinstance(shared, np.ndarray):
            supported = np.unique(labels[shared])
        else:
            supported = torch.unique(torch.as_tensor(labels, device=shared.device)[shared]).tolist()
        if not np.isin(large, supported).all():
            return None
    return [points[index] for index in selected]


def retry_background_candidate(model, predict_arguments, result, primary_points, maximum, prompt_points, offset, prompt_box, started, *, on_error=None, measure_primary=editor_contour_metrics):
    # Leave time for a second inference within the 45-second process timeout.
    if not prompt_points or time.perf_counter() - started >= 15:
        return None
    box = predict_arguments["bboxes"]
    local_points = [
        [x - offset[0], y - offset[1], label] for x, y, label in prompt_points
    ]
    inset = inset_box_for_retry(box, local_points)
    if inset is None:
        return None

    # This optional pass must leave the first response usable when the retry fails.
    try:
        import numpy as np

        source = result.orig_img
        height, width = source.shape[:2]
        left, top, right, bottom = box
        if source.ndim != 3 or source.shape[2] != 3 or source.shape[:2] != tuple(result.orig_shape):
            return None
        if not (0 <= left < right <= width and 0 <= top < bottom <= height):
            return None

        local = np.asarray(local_points, dtype=np.float64)
        if not (np.isfinite(local).all() and np.all(local[:, :2] >= 0)
                and np.all(local[:, :2] < (width, height))):
            return None
        clicks = np.rint(local[:, :2]).astype(np.int64)
        if not np.all(clicks < (width, height)):
            return None
        # Rounded centers must also remain in the retry box.
        positive_clicks = clicks[local[:, 2] == 1]
        if not np.all((positive_clicks >= inset[:2]) & (positive_clicks < inset[2:])):
            return None

        expected = local[:, 2] == 1
        primary = measure_primary(primary_points, (width, height), offset, clicks, box)
        if primary is None or np.array_equal(primary[0], expected) or time.perf_counter() - started >= 15:
            return None

        results = model.predict(**dict(predict_arguments, source=source, bboxes=inset))
        if len(results) != 1 or tuple(results[0].orig_shape) != (height, width):
            return None
        masks = results[0].masks
        if masks is None or len(masks.xy) != 1 or masks.data.shape != (1, height, width):
            return None
        mask = masks.data[0]
        if (mask[clicks[:, 1].tolist(), clicks[:, 0].tolist()] != 0).tolist() != expected.tolist():
            return None
        area = foreground_area(int(mask.sum().item()))
        polygon = limit_polygon_points(
            list(masks.xy[0]), maximum, mask=mask, prompt_points=prompt_points,
            offset=offset, prompt_box=prompt_box,
        )
        if len(polygon) < 3:
            return None
        points = [(round(float(x) + offset[0], 3), round(float(y) + offset[1], 3)) for x, y in polygon]
        candidate = editor_contour_metrics(points, (width, height), offset, clicks, box)
        if candidate is not None and np.array_equal(candidate[0], expected) and candidate[1] <= primary[1]:
            return points, area
    except Exception:
        if on_error is not None:
            on_error()
        return None
    return None


def feature_predictor_type(model, *, remember_masks=False):
    try:
        from ultralytics.models.sam.predict import Predictor
    except ImportError:
        return None
    segment = getattr(model, "task_map", {}).get("segment", {})
    if segment.get("predictor") is not Predictor or not callable(getattr(Predictor, "get_im_features", None)):
        return None

    class SameImagePredictor(Predictor):
        def get_im_features(self, im):
            self.features = super().get_im_features(im)
            return self.features


    if not remember_masks or not callable(getattr(Predictor, "_inference_features", None)):
        return SameImagePredictor

    class MaskMemoryPredictor(SameImagePredictor):
        prior_logits = None
        latest_logits = None

        def _inference_features(self, features, bboxes=None, points=None, labels=None, masks=None,
                                multimask_output=False):
            prior = self.prior_logits if masks is None and not multimask_output else masks
            logits, scores = super()._inference_features(features, bboxes, points, labels, prior, multimask_output)
            # The decoder logits already use the model's padded 256x256 input grid.
            self.latest_logits = (
                logits.detach().clone().unsqueeze(1)
                if tuple(logits.shape) == (1, 256, 256) and logits.isfinite().all()
                else None
            )
            return logits, scores

    return MaskMemoryPredictor


@contextmanager
def reuse_image_features(model, device, prompt_points):
    predictor_type = None
    if device == "cpu" and {label for _, _, label in prompt_points} == {0, 1}:
        predictor_type = feature_predictor_type(model)
    if predictor_type is None:
        yield {}
        return

    try:
        yield {"predictor": predictor_type}
    finally:
        predictor = model.predictor
        if isinstance(predictor, predictor_type):
            predictor.features = None


class ImageSession:
    """Keep one CPU model and the features for one decoded image region."""

    def __init__(self, *, compare_candidates=False):
        self.compare_candidates = compare_candidates
        self.clear()

    def clear(self):
        self.model = None
        self.identity = None
        self.crop = None
        self.predictor_type = None
        self.history = OrderedDict()
        self.history_key = None

    def prepare(self, load_model, weights, image, device, crop, weights_hash, image_hash):
        identity = (weights, weights_hash, image, image_hash, device)
        if self.identity != identity:
            self.clear()
            model = load_model(str(weights))
            predictor_type = feature_predictor_type(model, remember_masks=self.compare_candidates) if device == "cpu" else None
            if predictor_type is None:
                return model, {}
            self.model = model
            self.identity = identity
            self.predictor_type = predictor_type
        if self.crop != crop and self.model.predictor is not None:
            self.model.predictor.features = None
        self.crop = crop
        return self.model, {"predictor": self.predictor_type}


    def remember(self, clicks, state):
        self.history[clicks] = state
        self.history.move_to_end(clicks)
        if len(self.history) > 16:
            # Keep the initial box state and the fifteen most recent point prefixes.
            oldest = next(key for key in self.history if key)
            del self.history[oldest]

    def alternate(self, clicks, generate):
        if clicks in self.history:
            return self.history[clicks][0]
        prefix_length = next(
            (i for i in range(len(clicks) - 1, -1, -1) if clicks[:i] in self.history), -1,
        )
        if len(clicks) - prefix_length > 4:
            return None
        state = self.history.get(clicks[:prefix_length]) if prefix_length >= 0 else None
        for count in range(prefix_length + 1, len(clicks) + 1):
            prefix = clicks[:count]
            state = generate(prefix, state)
            self.remember(prefix, state)
        return state[0]


def same_candidate_pixels(first, second, size):
    import cv2
    import numpy as np

    coords = [
        np.clip(np.rint(np.asarray([(p["x"], p["y"]) for p in polygon], dtype=np.float32)),
                0, np.asarray(size) - 1).astype(np.int32)
        for polygon in (first, second)
    ]
    if np.array_equal(*coords):
        return True
    bounds = [cv2.boundingRect(vertices) for vertices in coords]
    if bounds[0] != bounds[1]:
        return False
    x, y, width, height = bounds[0]
    masks = [np.zeros((height, width), dtype=np.uint8) for _ in coords]
    for mask, vertices in zip(masks, coords):
        cv2.fillPoly(mask, [vertices - np.array([x, y], dtype=np.int32)], 1)
    return np.array_equal(*masks)


def prepare_input(image, args, box, clicks):
    left, top, right, bottom = box
    predict_arguments: dict[str, Any] = {
        "source": str(image),
        "bboxes": [left, top, right, bottom],
        "device": args.device,
        "verbose": False,
    }
    offset_x = offset_y = 0
    crop = read_prompt_crop(image, (args.x, args.y, right, bottom), clicks)
    if crop is not None:
        pixels, (offset_x, offset_y), _ = crop
        predict_arguments["source"] = pixels
        predict_arguments["bboxes"] = [
            left - offset_x, top - offset_y, right - offset_x, bottom - offset_y
        ]
    if clicks:
        # Box batch is one object, so all correction points belong to that same prompt batch.
        predict_arguments["points"] = [
            [[px - offset_x, py - offset_y] for px, py, _ in clicks]
        ]
        predict_arguments["labels"] = [[point[2] for point in clicks]]

    crop_signature = ((offset_x, offset_y), crop[0].shape, crop[2]) if crop is not None else None
    return predict_arguments, crop_signature


def infer_candidate(model, predict_arguments, predictor_arguments, maximum, clicks, offset, box, started,
                    on_error=None):
    offset_x, offset_y = offset
    results = model.predict(**predict_arguments, **predictor_arguments)
    result = results[0] if results else None
    masks = getattr(result, "masks", None)
    polygons = list(getattr(masks, "xy", []) or [])
    if not polygons:
        raise EmptyMask("MobileSAM returned no mask for the prompt box")

    index = max(range(len(polygons)), key=lambda i: len(polygons[i]))
    data = getattr(masks, "data", None)
    if data is None or index >= len(data):
        raise RuntimeError("MobileSAM mask and contour counts disagree")
    mask = data[index]
    contour = list(polygons[index])
    mask_area = foreground_area(int(mask.sum().item()))
    polygon = limit_polygon_points(
        contour,
        maximum,
        mask=mask,
        prompt_points=clicks,
        offset=(offset_x, offset_y),
        prompt_box=box,
    )
    points = [
        {"x": round(float(point[0]) + offset_x, 3), "y": round(float(point[1]) + offset_y, 3)}
        for point in polygon
    ]
    if len(points) < 3:
        raise RuntimeError("MobileSAM returned a mask contour with fewer than three points")

    predictor = getattr(model, "predictor", None)
    logits = getattr(predictor, "latest_logits", None)
    primary_observation = None

    def measure_primary(*args):
        nonlocal primary_observation
        primary_observation = editor_contour_metrics(*args)
        return primary_observation

    retry = retry_background_candidate(
        model, predict_arguments, result, [(point["x"], point["y"]) for point in points],
        maximum, clicks, offset, box, started,
        on_error=on_error, measure_primary=measure_primary,
    )
    if retry is not None:
        retry_points, mask_area = retry
        points = [{"x": x, "y": y} for x, y in retry_points]
        logits = getattr(predictor, "latest_logits", None)
    elif clicks and len(contour) > max(16, min(1024, int(maximum))) and time.perf_counter() - started < 15:
        # Recovery is optional and uses this prediction even if the retry changed model state.
        try:
            if tuple(mask.shape) == tuple(result.orig_shape):
                repaired = restore_prompt_contour(
                    contour, polygon, maximum, mask, clicks, offset, box, primary_observation=primary_observation,
                )
                if repaired is not None:
                    points = [
                        {"x": round(float(x) + offset_x, 3), "y": round(float(y) + offset_y, 3)}
                        for x, y in repaired
                    ]
        except Exception:
            # Keep the primary result when the optional geometry or device comparison fails.
            pass
    return points, mask_area, result, logits


def candidate_payload(args, weights, image, weights_hash, box, clicks, size, points, mask_area,
                      elapsed_ms, versions):
    xs = [point["x"] for point in points]
    ys = [point["y"] for point in points]
    return {
        "success": True,
        "mode": "box-and-point-prompt" if clicks else "box-prompt",
        "model": "MobileSAM",
        "weightsPath": str(weights),
        "weightsSha256": weights_hash,
        "imagePath": str(image),
        "imageWidth": size[0],
        "imageHeight": size[1],
        "promptBox": list(box),
        "promptPoints": [
            {"x": point[0], "y": point[1], "label": point[2]}
            for point in clicks
        ],
        "maximumPolygonPoints": max(16, min(1024, int(args.max_polygon_points))),
        "bounds": {
            "x": min(xs),
            "y": min(ys),
            "width": max(xs) - min(xs),
            "height": max(ys) - min(ys),
        },
        "polygon": points,
        "maskArea": mask_area,
        "elapsedMs": round(elapsed_ms, 3),
        "device": args.device,
        **versions,
    }


def predict_mask(args: argparse.Namespace, session: ImageSession | None = None) -> dict[str, Any]:
    worker_started = time.perf_counter()
    weights = Path(args.weights).expanduser().resolve()
    image = Path(args.image).expanduser().resolve()
    if not weights.is_file():
        raise FileNotFoundError(f"MobileSAM weights not found: {weights}")
    if not image.is_file():
        raise FileNotFoundError(f"prompt image not found: {image}")
    if args.width <= 0 or args.height <= 0:
        raise ValueError("prompt box width and height must be positive")
    prompt_points = parse_prompt_points(args.point)

    from ultralytics import SAM, __version__ as ultralytics_version
    import torch

    left = max(0, args.x)
    top = max(0, args.y)
    right = left + args.width
    bottom = top + args.height
    started = time.perf_counter()
    if session is None:
        model = SAM(str(weights))
    else:
        weights_hash = file_sha256(weights)
        image_hash = file_sha256(image)
    box = (left, top, right, bottom)
    prediction, crop = prepare_input(image, args, box, prompt_points)
    if session is None:
        features = reuse_image_features(model, args.device, prompt_points)
    else:
        model, options = session.prepare(SAM, weights, image, args.device, crop, weights_hash, image_hash)
        features = nullcontext(options)

    offset, _, full_size = crop if crop is not None else ((0, 0), None, None)
    with features as predictor_arguments:
        points, mask_area, result, logits = infer_candidate(
            model, prediction, predictor_arguments, args.max_polygon_points, prompt_points, offset, box,
            worker_started, session.clear if session is not None else None,
        )
    elapsed_ms = (time.perf_counter() - started) * 1000.0

    original_shape = list(getattr(result, "orig_shape", []) or [])
    image_height = int(original_shape[0]) if len(original_shape) > 0 else 0
    image_width = int(original_shape[1]) if len(original_shape) > 1 else 0
    if full_size is not None:
        image_width, image_height = full_size
    size = (image_width, image_height)
    versions = {
        "ultralyticsVersion": ultralytics_version,
        "torchVersion": torch.__version__,
    }
    content_hash = file_sha256(weights) if session is None else weights_hash
    payload = candidate_payload(args, weights, image, content_hash, box, prompt_points, size,
                                points, mask_area, elapsed_ms, versions)
    if (session is not None and session.compare_candidates and session.model is model
            and hasattr(model.predictor, "prior_logits") and all(size)
            and time.perf_counter() - worker_started < 15):
        key = (box, args.max_polygon_points, size)
        if session.history_key != key:
            session.history.clear()
            session.history_key = key
        clicks = tuple(tuple(point) for point in prompt_points)
        if not clicks:
            session.history.clear()
            session.remember(clicks, (payload, logits, crop))
        else:
            def generate(prefix, previous):
                if time.perf_counter() - worker_started >= 15:
                    raise TimeoutError("optional Smart Mask candidate exceeded its time budget")
                prediction, region = prepare_input(image, args, box, prefix)
                model, options = session.prepare(SAM, weights, image, args.device, region, weights_hash, image_hash)
                origin = region[0] if region is not None else (0, 0)
                prior = previous[1] if previous is not None and previous[2] == region else None
                predictor = model.predictor
                predictor.prior_logits = prior
                alternative_started = time.perf_counter()
                try:
                    contour, area, _, logits = infer_candidate(
                        model, prediction, options, args.max_polygon_points, prefix, origin, box,
                        alternative_started,
                    )
                except EmptyMask:
                    return None, prior, region
                finally:
                    predictor.prior_logits = None
                alternative = candidate_payload(
                    args, weights, image, weights_hash, box, prefix, size, contour, area,
                    (time.perf_counter() - alternative_started) * 1000.0, versions,
                )
                return alternative if prior is not None else None, logits, region

            try:
                alternative = session.alternate(clicks, generate)
                if alternative is not None and not same_candidate_pixels(points, alternative["polygon"], size):
                    payload["alternative"] = alternative
            except Exception:
                # A failed optional candidate must not invalidate a successful primary result.
                session.clear()

    if session is not None and (file_sha256(weights) != weights_hash or file_sha256(image) != image_hash):
        raise ValueError("MobileSAM weights or prompt image changed during inference")
    return payload


def run(args: argparse.Namespace) -> int:
    print(compact_json(predict_mask(args)))
    return 0


def failure(error: Exception) -> dict[str, Any]:
    return {"success": False, "errorCode": type(error).__name__, "error": str(error)}


def run_session() -> int:
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    session = ImageSession(compare_candidates=True)
    try:
        for line in sys.stdin:
            request_id = None
            try:
                request = json.loads(line)
                if isinstance(request, dict) and type(request.get("id")) is int:
                    request_id = request["id"]
                arguments = request.get("args") if isinstance(request, dict) else None
                if request_id is None or not isinstance(arguments, list) or not all(isinstance(v, str) for v in arguments):
                    raise ValueError("invalid MobileSAM session request")
                with redirect_stdout(sys.stderr):
                    try:
                        args = parse_args(arguments)
                    except SystemExit as error:
                        raise ValueError("invalid MobileSAM session arguments") from error
                    if args.self_test:
                        raise ValueError("self-test is a standalone command")
                    payload = predict_mask(args, session)
            except Exception as error:
                session.clear()
                payload = failure(error)
            print("OVL_SMART_MASK " + compact_json({"id": request_id, "payload": payload}), flush=True)
    finally:
        session.clear()
    return 0


def main() -> int:
    if sys.argv[1:] == ["--session"]:
        return run_session()
    args = parse_args()
    if args.self_test:
        return self_test()
    try:
        return run(args)
    except Exception as error:
        print(compact_json(failure(error)), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
