"""Compare saved observation windows against a frozen seasonal reference."""

import argparse
import json
import math
import re
import statistics
from collections import defaultdict
from itertools import chain, islice, zip_longest
from pathlib import Path

# Match the image_stats keys without loading its OpenCV/NumPy dependencies.
IMAGE_STATS = ("brightness", "contrast", "sharpness", "noise")
METRICS = (*IMAGE_STATS, "invalid_fraction", "normal_score", "false_positive_rate")
REVIEW_LIMIT = 20


def _text(value, field):
    if not isinstance(value, str) or not value or value != value.strip():
        raise ValueError(f"{field} must be nonempty text without surrounding whitespace")
    return value


def _number(value, field, minimum=-math.inf, maximum=math.inf):
    if (type(value) not in (float, int) or not minimum <= value <= maximum
            or not math.isfinite(value)):
        raise ValueError(f"{field} must be a finite number in range")
    return value


def _validate(document):
    size = document["window_size"]
    if type(size) is not int or size < 1:
        raise ValueError("window_size must be a positive integer")
    limits = document["alert_limits"]
    if not isinstance(limits, dict) or set(limits) != set(METRICS):
        raise ValueError("alert_limits must specify every monitored metric")
    for metric, limit in limits.items():
        upper = 1 if metric in ("invalid_fraction", "false_positive_rate") else math.inf
        if _number(limit, metric, 0, upper) == 0:
            raise ValueError("alert limits must be positive")

    minimums = document.get("minimum_observations", {})
    if (not isinstance(minimums, dict) or not minimums.keys() <= set(METRICS)
            or any(type(count) is not int or count < 1 for count in minimums.values())):
        raise ValueError("minimum_observations must map supported metrics to positive integers")
    minimums = {metric: minimums.get(metric, 1) for metric in METRICS}

    rows = document["observations"]
    if not isinstance(rows, list) or not rows:
        raise ValueError("observations must be a nonempty list")
    reference = defaultdict(list)
    monitoring = defaultdict(list)
    seen = set()
    last_sequence = -1
    context = None
    measured_fraction = None
    for row in rows:
        sample_id = _text(row["id"], "id")
        sequence = row["sequence"]
        if sample_id in seen:
            raise ValueError("duplicate observation id")
        if type(sequence) is not int or sequence <= last_sequence:
            raise ValueError("sequence must be a strictly increasing nonnegative integer")
        seen.add(sample_id)
        last_sequence = sequence
        model = row["model_hash"]
        settings = row["settings"]
        if model is None:
            if row.get("score") is not None or row.get("decision") is not None:
                raise ValueError("sensor-only observations must omit or null score and decision")
        elif not isinstance(model, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", model):
            raise ValueError("model_hash must be a SHA-256 hex digest or explicit null")
        if not isinstance(settings, dict):
            raise ValueError("settings must be a JSON object")
        identity = (model.lower() if model is not None else None,
                    json.dumps(settings, sort_keys=True, allow_nan=False))
        if context is not None and context != identity:
            raise ValueError("observations mix model hashes or settings")
        context = identity

        lot = _text(row["lot"], "lot")
        season = _text(row["season"], "season")
        if type(row["valid"]) is not bool or row["label"] not in ("normal", "defect", "unknown"):
            raise ValueError("observation must declare valid and its label status")
        if row.get("decision") not in (None, "positive", "negative"):
            raise ValueError("decision must be positive, negative, or null")
        if row.get("score") is not None:
            _number(row["score"], "score")
        stats = row.get("image_stats")
        if stats is not None:
            if not isinstance(stats, dict) or not stats.keys() <= set(IMAGE_STATS):
                raise ValueError("image_stats must contain only the supported metrics")
            for metric, value in stats.items():
                if value is not None:
                    _number(value, metric, 0)
        fraction = row.get("invalid_fraction")
        has_fraction = fraction is not None
        if measured_fraction is not None and measured_fraction != has_fraction:
            raise ValueError("observations mix measured invalid fractions and frame invalidity")
        measured_fraction = has_fraction
        if has_fraction:
            _number(fraction, "invalid_fraction", 0, 1)

        phase = row["phase"]
        if phase == "reference":
            if monitoring or "condition" in row or "reference_season" in row:
                raise ValueError("reference rows must precede monitoring and omit monitoring fields")
            reference[season].append(row)
        elif phase == "monitoring":
            baseline = _text(row["reference_season"], "reference_season")
            if row["condition"] not in ("stable", "changed", "unknown"):
                raise ValueError("condition must be stable, changed, or unknown")
            monitoring[(lot, season, baseline)].append(row)
        else:
            raise ValueError("phase must be reference or monitoring")
    if not reference or not monitoring:
        raise ValueError("both reference and monitoring observations are required")
    return size, limits, minimums, context, measured_fraction, reference, monitoring


def _measurements(row, measured_fraction):
    values = {"invalid_fraction": (row["invalid_fraction"] if measured_fraction
                                    else int(not row["valid"]))}
    if row["valid"]:
        values.update(row.get("image_stats") or {})
        if row["label"] == "normal":
            values["normal_score"] = row.get("score")
            if row.get("decision") is not None:
                values["false_positive_rate"] = int(row["decision"] == "positive")
    return values


def _summarize(rows, measured_fraction):
    samples = {metric: [] for metric in METRICS}
    for row in rows:
        for metric, value in _measurements(row, measured_fraction).items():
            if value is not None:
                samples[metric].append((row["id"], value))
    metrics = {}
    for metric, eligible in samples.items():
        values = [value for _, value in eligible]
        count = len(values)
        metrics[metric] = {
            "value": statistics.mean(values) if count else None,
            "denominator": count,
            "min": min(values) if count else None,
            "max": max(values) if count else None,
        }
        if metric == "false_positive_rate":
            metrics[metric]["numerator"] = sum(values)
    valid = [row for row in rows if row["valid"]]
    counts = {
        "observations": len(rows),
        "valid": len(valid),
        "invalid": len(rows) - len(valid),
        "valid_confirmed_normal": sum(row["label"] == "normal" for row in valid),
        "valid_confirmed_defect": sum(row["label"] == "defect" for row in valid),
        "valid_unknown_label": sum(row["label"] == "unknown" for row in valid),
    }
    for metric in METRICS:
        if metric in IMAGE_STATS:
            eligible_count = counts["valid"]
        elif metric == "invalid_fraction":
            eligible_count = counts["observations"]
        else:
            eligible_count = counts["valid_confirmed_normal"]
        metrics[metric]["missing"] = eligible_count - metrics[metric]["denominator"]
    return {"counts": counts, "metrics": metrics}, samples


def _compare(window, reference, limits, minimums, samples):
    compared = {}
    withheld = {}
    alerts = []
    review_ids = set()
    for metric, limit in limits.items():
        current = window["metrics"][metric]
        baseline = reference["metrics"][metric] if reference is not None else None
        reasons = []
        for side, stats in (("monitoring", current), ("reference", baseline)):
            count = stats["denominator"] if stats is not None else 0
            if count == 0:
                reasons.append(f"{side}_missing")
            elif count < minimums[metric]:
                reasons.append(f"{side}_insufficient")
        if reasons:
            withheld[metric] = reasons
        if reasons or window["partial"]:
            continue
        delta = _number(current["value"] - baseline["value"], "metric delta")
        compared[metric] = delta
        if abs(delta) > limit:
            alerts.append(metric)
            # Review the strongest observation in the direction of the change.
            extreme = max if delta > 0 else min
            review_ids.add(extreme(samples[metric], key=lambda sample: sample[1])[0])
    return compared, withheld, alerts, review_ids


def build_report(document):
    """Use fixed windows within each lot/season/reference-season stream."""
    size, limits, minimums, context, measured_fraction, reference, monitoring = _validate(document)
    # Use schema order for deterministic alert and review ordering.
    limits = {metric: limits[metric] for metric in METRICS}
    reference_reports = {
        season: _summarize(rows, measured_fraction)[0] for season, rows in reference.items()
    }
    windows = []
    episodes = []
    for (lot, season, reference_season), rows in monitoring.items():
        group = {"lot": lot, "season": season, "reference_season": reference_season}
        baseline = reference_reports.get(reference_season)
        episode_at = {}
        episode = None
        for index, row in enumerate(rows):
            if row["condition"] != "changed":
                episode = None
                continue
            if episode is None:
                episode = {
                    **group, "first_sequence": row["sequence"],
                    "first_alarm_sequence": None, "first_alarm_delay_observations": None,
                }
                episodes.append(episode)
                episode_start = index
            episode_at[index] = episode, episode_start

        for start in range(0, len(rows), size):
            chunk = rows[start:start + size]
            summary, samples = _summarize(chunk, measured_fraction)
            conditions = {row["condition"] for row in chunk}
            condition = next(iter(conditions)) if len(conditions) == 1 else "mixed"
            end_sequence = chunk[-1]["sequence"]
            window = {
                **group, **summary, "condition": condition,
                "first_sequence": chunk[0]["sequence"], "last_sequence": end_sequence,
                "partial": len(chunk) < size, "has_reference": baseline is not None,
            }
            deltas, withheld, alerts, review_ids = _compare(window, baseline, limits, minimums, samples)
            window.update(
                deltas=deltas, withheld_metrics=withheld, alerts=alerts,
                review_sample_ids=[row["id"] for row in chunk if row["id"] in review_ids],
            )
            if condition == "changed" and alerts:
                current_episode, first_index = episode_at[start]
                if current_episode["first_alarm_sequence"] is None:
                    current_episode["first_alarm_sequence"] = end_sequence
                    current_episode["first_alarm_delay_observations"] = start + len(chunk) - 1 - first_index
            windows.append(window)

    windows.sort(key=lambda window: window["last_sequence"])
    stable = [window for window in windows if window["condition"] == "stable" and window["deltas"]]
    false_alarms = [window["last_sequence"] for window in stable if window["alerts"]]
    review_groups = defaultdict(list)
    for window in windows:
        if window["review_sample_ids"]:
            key = (window["lot"], window["season"], window["reference_season"])
            review_groups[key].extend(window["review_sample_ids"])
    # Candidates within each stream follow observation order and IDs are globally unique.
    review_rounds = zip_longest(*review_groups.values())
    review_ids = list(islice(filter(None, chain.from_iterable(review_rounds)), REVIEW_LIMIT))
    return {
        "schema": "ovl-edge-drift-report-v1",
        "model_hash": context[0], "settings": json.loads(context[1]),
        "window_size": size, "alert_limits": limits, "minimum_observations": minimums,
        "invalid_fraction_basis": "measured_fraction" if measured_fraction else "frame_invalidity",
        "references": reference_reports,
        "windows": windows,
        "changed_episodes": sorted(episodes, key=lambda episode: episode["first_sequence"]),
        "stable_windows": {
            "false_alarm_windows": len(false_alarms), "denominator": len(stable),
            "false_alarm_rate": len(false_alarms) / len(stable) if stable else None,
            "false_alarm_last_sequences": false_alarms,
        },
        "review_sample_ids": review_ids,
    }


def _unique_object(entries):
    result = dict(entries)
    if len(result) != len(entries):
        raise ValueError("duplicate JSON key")
    return result


def _finite_float(value):
    return _number(float(value), "JSON number")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--input", type=Path, required=True, help="saved chronological observations")
    parser.add_argument("--output", type=Path, required=True, help="new report path")
    args = parser.parse_args(argv)
    try:
        document = json.loads(args.input.read_text(encoding="utf-8-sig"), object_pairs_hook=_unique_object,
                              parse_float=_finite_float, parse_constant=_finite_float)
        report = build_report(document)
        data = (json.dumps(report, indent=2, sort_keys=True, allow_nan=False) + "\n").encode("utf-8")
        with args.output.open("xb") as output:
            output.write(data)
    except (OSError, ValueError, KeyError, TypeError, OverflowError, RecursionError) as error:
        parser.exit(2, f"drift_report: {error}\n")


if __name__ == "__main__":
    main()
