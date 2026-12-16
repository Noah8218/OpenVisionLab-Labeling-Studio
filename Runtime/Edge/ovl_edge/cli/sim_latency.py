"""Summarize a saved machine simulator request CSV without starting the simulator."""

from __future__ import annotations

import argparse
import csv
import json
import math
from collections import Counter
from pathlib import Path

from ovl_edge.pipeline import percentile

TIMING_COLUMNS = {
    "e2e_ms": "request_to_simulator_applied_ms",
    "result_wait_ms": "result_wait_ms",
    "tick_wait_ms": "tick_wait_ms",
    "worker_service_us": "worker_service_ms",
}
REQUIRED_COLUMNS = {"seq", "image", "outcome", "code", *TIMING_COLUMNS}

# These names are emitted by machine_sim.outcome_name and the simulator itself.
OUTCOME_CATEGORIES = {
    "applied_pass": "applied_verdict",
    "applied_ng": "applied_verdict",
    "worker_hold": "hold",
    "worker_model_error": "error",
    "worker_input_mismatch": "error",
    "worker_rule_missing": "error",
    "timeout": "timeout",
    "worker_timeout": "timeout",
    "frame_hash_mismatch": "frame_hash_mismatch",
}


def _nonnegative(value: str, field: str) -> float:
    try:
        number = float(value)
    except ValueError:
        raise ValueError(f"{field} must be finite and non-negative") from None
    if not math.isfinite(number) or number < 0:
        raise ValueError(f"{field} must be finite and non-negative")
    return number


def _stats(values: list[float], rows: int) -> dict:
    return {
        "observations": len(values),
        "unavailable": rows - len(values),
        "p50": percentile(values, 0.50) if values else None,
        "p95": percentile(values, 0.95) if values else None,
        "p99": percentile(values, 0.99) if values else None,
        "max": max(values, default=None),
    }


def _request_rate(
    timestamps: list[float], rows: int, complete_sequence: bool, has_timestamps: bool
) -> dict:
    span = max(timestamps) - min(timestamps) if len(timestamps) >= 2 else None
    rate = None
    if not has_timestamps:
        reason = "t_request_s column absent"
    elif len(timestamps) != rows:
        reason = "request timestamps missing"
    elif span is None or span == 0:
        reason = "at least two distinct request timestamps required"
    elif not complete_sequence or any(later < earlier for earlier, later in zip(timestamps, timestamps[1:])):
        reason = "timestamps or sequence do not describe a complete ordered request series"
    else:
        rate = (rows - 1) / span
        reason = None
        if not math.isfinite(rate):
            rate = None
            reason = "request timestamp precision insufficient for a finite rate"
    return {
        "request_timestamp_observations": len(timestamps),
        "request_timestamp_unavailable": rows - len(timestamps),
        "observed_request_timestamp_span_s": span,
        "observed_request_rate_hz": rate,
        "rate_method": "(requests - 1) / (last request timestamp - first request timestamp)",
        "rate_unavailable_reason": reason,
    }


def report(path: Path, deadline_ms: float | None = None) -> dict:
    """Read one simulator run and summarize observed rows."""
    if deadline_ms is not None:
        deadline_ms = _nonnegative(str(deadline_ms), "deadline_ms")
    sequences = set()
    outcomes = Counter()
    categories = Counter()
    timings = {name: [] for name in TIMING_COLUMNS.values()}
    timestamps = []
    rows = 0
    complete_sequence = True
    with path.open(encoding="utf-8-sig", newline="") as source:
        reader = csv.reader(source, strict=True)
        columns = next(reader, [])
        missing = REQUIRED_COLUMNS.difference(columns)
        if missing:
            raise ValueError(f"missing required CSV columns: {', '.join(sorted(missing))}")
        if len(columns) != len(set(columns)) or "" in columns:
            raise ValueError("CSV column names must be nonempty and unique")
        for values in reader:
            if len(values) != len(columns):
                raise ValueError(f"CSV line {reader.line_num}: expected {len(columns)} fields")
            row = dict(zip(columns, values))
            try:
                seq_text = row["seq"]
                if not seq_text.isascii() or not seq_text.isdecimal() or int(seq_text) < 1:
                    raise ValueError("seq must be a positive integer")
                seq = int(seq_text)
                outcome = row["outcome"].strip()
                if not row["image"].strip() or not outcome or not row["code"].isascii() or not row["code"].isdecimal():
                    raise ValueError("image, outcome and an unsigned integer code are required")
                cells = [row[name].strip() for name in TIMING_COLUMNS]
                if outcome == "timeout" and any(cells):
                    raise ValueError("a simulator timeout cannot have measured timings")
                if all(cells):
                    for (column, name), cell in zip(TIMING_COLUMNS.items(), cells):
                        value = _nonnegative(cell, column)
                        timings[name].append(value / 1000 if column == "worker_service_us" else value)
                elif outcome != "timeout" or any(cells):
                    raise ValueError("all timings are required except for an unmeasured simulator timeout")
                timestamp = row.get("t_request_s", "").strip()
                if timestamp:
                    timestamps.append(_nonnegative(timestamp, "t_request_s"))
            except ValueError as exc:
                raise ValueError(f"CSV line {reader.line_num}: {exc}") from exc
            rows += 1
            sequences.add(seq)
            complete_sequence = complete_sequence and seq == rows
            outcomes[outcome] += 1
            categories[OUTCOME_CATEGORIES.get(outcome, "unknown")] += 1

    applied = timings["request_to_simulator_applied_ms"]
    result = {
        "source_csv": str(path),
        "scope": "saved simulator observations",
        "timing_basis": "Simulator monotonic time from request issuance to result observation and next-tick apply timestamp.",
        "request_rows": rows,
        "outcome_counts": dict(sorted(outcomes.items())),
        "outcomes": {
            category: categories[category]
            for category in ("applied_verdict", "hold", "unknown", "error", "timeout", "frame_hash_mismatch")
        },
        "simulator_applied_block_rows": len(applied),
        "sequence": {
            "unique": len(sequences),
            "duplicate_rows": rows - len(sequences),
            "missing_through_last_observed_seq": max(sequences, default=0) - len(sequences),
        },
        "timings": {name: _stats(values, rows) for name, values in timings.items()},
        "percentile_method": "linear interpolation at zero-based index (observations - 1) * quantile",
        "requests": _request_rate(timestamps, rows, complete_sequence, "t_request_s" in columns),
        "unavailable_from_csv": [
            "acquisition_to_verdict_return_latency",
            "peak_memory",
            "input_sizes",
            "operating_conditions",
            "cold_start_warmup_burst_segmentation",
            "expected_total_and_trailing_or_physical_losses",
        ],
    }
    if deadline_ms is not None:
        result["deadline"] = {
            "caller_supplied_ms": deadline_ms,
            "measured_strictly_over": sum(value > deadline_ms for value in applied),
            "measured_at_or_below": sum(value <= deadline_ms for value in applied),
            "unavailable": rows - len(applied),
        }
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("csv", type=Path, help="saved sim_requests.csv")
    parser.add_argument("--out", type=Path, required=True, help="new JSON file")
    parser.add_argument("--deadline-ms", type=float, help="caller-supplied request-to-simulator-applied budget")
    args = parser.parse_args(argv)
    try:
        output = json.dumps(report(args.csv, args.deadline_ms), indent=2, allow_nan=False)
        with args.out.open("x", encoding="utf-8", newline="\n") as destination:
            destination.write(output + "\n")
    except (OSError, ValueError, csv.Error) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
