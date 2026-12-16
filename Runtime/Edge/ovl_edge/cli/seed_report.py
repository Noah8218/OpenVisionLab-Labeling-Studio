"""Report all declared seeds for one fixed training configuration and evaluation.

    python -m ovl_edge.cli.seed_report manifest.json --out report.json

Declare design (planned or retrospective), tuning_budget_trials (search trials
apart from seed repeats, null only for an unknown historical budget), seeds,
source (g01 or historical_2d), split, evaluation_fingerprint, training_config_sha256
and runs. Each run repeats the three comparison fields, plus seed, status,
elapsed_seconds and either metrics or reason. Both digests are caller declarations.
For g01 use C3DEvaluationPlan.Fingerprint and counts from C3DInspectionScore:
event FN/(TP+FN), part FN/(TP+FN) and part FP/(FP+TN) as [numerator, denominator].
"""

from __future__ import annotations

import argparse
import json
import math
import re
import statistics
from pathlib import Path

IDENTITY = ("split", "evaluation_fingerprint", "training_config_sha256")
G02_METRICS = {"event_miss_rate", "part_miss_rate", "part_false_alarm_rate"}
STATUSES = ("completed", "failed", "cancelled", "not_run", "missing")


def _count(value):
    return type(value) is int and value >= 0


def _stats(values):
    return {
        "n": len(values),
        "mean": statistics.mean(values) if values else None,
        "sample_variance": statistics.variance(values) if len(values) > 1 else None,
    }


def _rates(metrics, source):
    if not isinstance(metrics, dict) or not metrics:
        raise ValueError("completed run requires metric count pairs")
    if source == "g01":
        if metrics.keys() != G02_METRICS:
            raise ValueError("expected G02 event miss, part miss and part false alarm counts")
    else:
        conditions = {key.rpartition("/")[0] for key in metrics}
        if "" in conditions or metrics.keys() != {
            f"{condition}/{name}" for condition in conditions for name in ("escape", "false_reject")
        }:
            raise ValueError("expected historical escape and false_reject pairs per condition")
    rates = {}
    for key, pair in metrics.items():
        if not isinstance(pair, list) or len(pair) != 2 or not all(map(_count, pair)) or pair[0] > pair[1]:
            raise ValueError(f"{key}: expected 0 <= numerator <= denominator")
        rates[key] = pair[0] / pair[1] if pair[1] else None
    return rates


def report(manifest):
    """Keep declared order, account for missing seeds and never pool across metrics."""
    if not isinstance(manifest, dict) or manifest.get("source") not in ("g01", "historical_2d"):
        raise ValueError("expected a g01 or historical_2d manifest")
    if manifest.keys() - {*IDENTITY, "source", "design", "tuning_budget_trials", "seeds", "runs", "provenance"}:
        raise ValueError("unexpected manifest fields")
    design = manifest.get("design")
    budget = manifest["tuning_budget_trials"]
    if design not in ("planned", "retrospective") or not (
        _count(budget) or (budget is None and design == "retrospective")
    ):
        raise ValueError("declare design and a nonnegative tuning budget (null only for retrospective)")
    if manifest["split"] not in ("valid", "test"):
        raise ValueError("expected valid or test split")
    for key in IDENTITY[1:]:
        digest = manifest[key]
        if not isinstance(digest, str) or not re.fullmatch("[0-9a-fA-F]{64}", digest):
            raise ValueError(f"{key}: expected SHA-256")

    seeds = manifest["seeds"]
    if not isinstance(seeds, list) or not seeds or not all(map(_count, seeds)) or len(set(seeds)) != len(seeds):
        raise ValueError("declare distinct nonnegative seeds")
    identity = {key: manifest[key] for key in IDENTITY}
    rows = {
        seed: dict(identity, seed=seed, status="missing", elapsed_seconds=None, reason="No run record for declared seed")
        for seed in seeds
    }
    if not isinstance(manifest["runs"], list):
        raise ValueError("expected a list of runs")
    seen = set()
    denominators = None
    for run in manifest["runs"]:
        if not isinstance(run, dict) or run.keys() - identity.keys() - {
            "seed", "status", "elapsed_seconds", "metrics", "reason"
        }:
            raise ValueError("unexpected run fields")
        seed = run["seed"]
        if not _count(seed) or seed not in rows or seed in seen:
            raise ValueError(f"duplicate or undeclared seed: {seed}")
        seen.add(seed)
        for key, value in identity.items():
            if run.get(key) != value:
                raise ValueError(f"seed {seed}: mismatched {key}")
        status, seconds = run["status"], run["elapsed_seconds"]
        if status not in STATUSES:
            raise ValueError(f"seed {seed}: unknown status")
        if seconds is None:
            if status not in ("missing", "not_run"):
                raise ValueError(f"seed {seed}: elapsed time required")
        elif status == "not_run" or type(seconds) not in (int, float) or not math.isfinite(seconds) or seconds < 0:
            raise ValueError(f"seed {seed}: invalid elapsed time")

        if status == "completed":
            if "reason" in run:
                raise ValueError(f"seed {seed}: completed run cannot have a failure reason")
            metrics = run["metrics"]
            rates = _rates(metrics, manifest["source"])
            current = {key: pair[1] for key, pair in metrics.items()}
            if denominators is not None and current != denominators:
                raise ValueError(f"seed {seed}: inconsistent metrics or evaluation denominators")
            denominators = current
            rows[seed] = dict(run, rates=rates)
        else:
            if "metrics" in run or not isinstance(run.get("reason"), str) or not run["reason"].strip():
                raise ValueError(f"seed {seed}: expected a reason and no metrics")
            rows[seed] = run

    runs = list(rows.values())
    elapsed = [r["elapsed_seconds"] for r in runs if r["elapsed_seconds"] is not None]
    summary = {}
    for key, denominator in (denominators or {}).items():
        values = [r["rates"][key] for r in runs if r["status"] == "completed" and denominator]
        summary[key] = dict(_stats(values), denominator_per_seed=denominator)
    return dict(
        manifest, runs=runs, identity_source="caller_declared", seed_count=len(seeds),
        status_counts={s: sum(r["status"] == s for r in runs) for s in STATUSES},
        elapsed_seconds=dict(_stats(elapsed), total=sum(elapsed) if elapsed else None),
        metric_summary=summary,
    )


def _unique_keys(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("duplicate JSON field")
    return obj


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        data = json.loads(args.manifest.read_text(encoding="utf-8-sig"), object_pairs_hook=_unique_keys)
        text = json.dumps(report(data), indent=2, allow_nan=False)
        with args.out.open("x", encoding="utf-8", newline="\n") as output:
            output.write(text + "\n")
    except (OSError, ValueError, KeyError, OverflowError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
