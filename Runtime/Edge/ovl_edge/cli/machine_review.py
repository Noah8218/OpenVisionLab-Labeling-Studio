"""Replay one local upstream request slot. No transport, device or model is started.

The trace contains simulator-only job, part, release and recheck metadata.
The register arrays are the existing Request and Result blocks, unmodified.
One job has one fresh session. Times are integer microseconds on one clock.
Only HOLD may be revisited, via a new request naming the preceding sequence.
"""

from __future__ import annotations

import argparse
import hashlib
import json
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

from ovl_edge.decision import ResultCode
from ovl_edge.modbus_map import FLAG_PENDING, REQUEST_SIZE, RESULT_SIZE, Request, Result


def _integer(value, name, minimum=0, maximum=2**63 - 1):
    if type(value) is not int or not minimum <= value <= maximum:
        raise ValueError(f"invalid {name}")
    return value


def _identifier(value, name):
    if not isinstance(value, str) or not value or value.strip() != value or not value.isprintable():
        raise ValueError(f"invalid {name}")
    return value


def _prefix(value, name):
    if not isinstance(value, str) or len(value) != 16:
        raise ValueError(f"invalid {name}")
    raw = bytes.fromhex(value)
    if len(raw) != 8 or not any(raw):
        raise ValueError(f"invalid {name}")
    return raw


def _registers(event, size):
    regs = event.get("regs")
    if not isinstance(regs, list) or len(regs) != size:
        raise ValueError(f"expected {size} registers")
    return [_integer(v, "register", 0, 65535) for v in regs]


@dataclass(frozen=True)
class _Job:
    name: str
    session: int
    revision: int
    model: bytes
    rule: bytes
    start: int


@dataclass
class _Pending:
    part: str
    request: Request
    requested: int
    observed: int | None = None
    tick: int | None = None
    result: Result | None = None
    reason: str | None = None


def _reason(job, pending, revision, channel):
    result = pending.result
    if channel != "active":
        return "unknown_channel"
    if type(revision) is not int or revision != job.revision:
        return "release_mismatch"
    if result.frame_sha_prefix != pending.request.frame_sha_prefix:
        return "frame_hash_mismatch"
    if result.model_sha_prefix != job.model:
        return "model_mismatch"
    if result.rule_sha_prefix != job.rule:
        return "rule_mismatch"
    if result.commit == 0 or result.qualifying > result.detections or result.top_score > 1:
        return "invalid_result"
    if result.service_us > pending.observed - pending.requested:
        return "inconsistent_duration"
    if result.code not in (ResultCode.PASS, ResultCode.NG):
        try:
            return "worker_" + ResultCode(result.code).name.lower()
        except ValueError:
            return "unknown_code"
    return None


def replay(trace: dict) -> dict:
    """Apply on the next simulator tick, keeping one final row per (job, part)."""
    if not isinstance(trace, dict) or trace.get("schema") != "ovl-machine-review/1":
        raise ValueError("unsupported simulator trace")
    budget = _integer(trace.get("deadline_us"), "deadline_us", 1)
    tick = _integer(trace.get("tick_us"), "tick_us", 1)
    end = _integer(trace.get("end_us"), "end_us")
    events = trace.get("events")
    if not isinstance(events, list) or not events:
        raise ValueError("a nonempty event list is required")

    jobs, sessions, early = set(), set(), set()
    requests, results, parts = {}, {}, {}
    attempts = []
    diagnostics = Counter()
    pending = job = None
    previous_time = last_seq = 0

    def finish(at, reason=None):
        nonlocal pending
        reason = reason or pending.reason
        code = ResultCode.HOLD if reason else ResultCode(pending.result.code)
        key = (job.name, pending.part)
        row = {
            "job": job.name, "part": pending.part, "session": job.session,
            "seq": pending.request.seq, "camera": pending.request.camera, "revision": job.revision,
            "attempt": parts[key]["attempt"] + 1 if key in parts else 1,
            "requested_us": pending.requested, "observed_us": pending.observed, "settled_us": at,
            "applied_us": at if pending.tick == at else None,
            "worker_code": pending.result.code if pending.result is not None else None,
            "frame_sha_prefix": pending.request.frame_sha_prefix.hex(),
            "elapsed_us": at - pending.requested, "verdict": code.name, "hold_reason": reason,
        }
        parts[key] = row
        attempts.append(row)
        pending = None

    def advance(at, final=False):
        if pending is None:
            return
        deadline = pending.requested + budget
        if pending.tick is not None and pending.tick <= min(at, deadline):
            finish(pending.tick)
        elif at > deadline or (final and at == deadline):
            finish(deadline, "timeout" if pending.observed is None else "tick_over_deadline")

    for event in events:
        if not isinstance(event, dict):
            raise ValueError("an event must be an object")
        at = _integer(event.get("at_us"), "at_us", previous_time, end)
        previous_time = at
        advance(at)
        action = event.get("event")
        if action == "job":
            name = _identifier(event.get("job"), "job")
            session = _integer(event.get("session"), "session", 1, 0xFFFFFFFF)
            if name in jobs or session in sessions:
                raise ValueError("each job change requires a new job and session")
            if pending is not None:
                finish(at, "job_changed")
            job = _Job(name, session, _integer(event.get("revision"), "revision"),
                       _prefix(event.get("model_sha_prefix"), "model_sha_prefix"),
                       _prefix(event.get("rule_sha_prefix"), "rule_sha_prefix"), at)
            jobs.add(name)
            sessions.add(session)
            last_seq = 0
        elif job is None:
            raise ValueError("the trace must start with a job")
        elif action in ("request", "recheck"):
            part = _identifier(event.get("part"), "part")
            regs = _registers(event, REQUEST_SIZE)
            request = Request.decode(regs)
            if request.session != job.session or not request.seq or regs[5] != FLAG_PENDING or not any(request.frame_sha_prefix):
                raise ValueError("invalid pending request for the current job")
            prior = _integer(event.get("recheck_of"), "recheck_of", 1, 0xFFFFFFFF) if action == "recheck" else None
            if action == "request" and "recheck_of" in event:
                raise ValueError("only a recheck can refer to an earlier request")
            key = (request.session, request.seq)
            if key in requests:
                if requests[key] != (part, request, prior):
                    raise ValueError("the request identity was reused for another input")
                diagnostics["duplicate_request"] += 1
                continue
            if request.seq <= last_seq:
                raise ValueError("new request sequences must increase within the job")
            if pending is not None:
                if pending.part == part:
                    raise ValueError("a pending inspection is not an eligible HOLD")
                finish(at, "slot_replaced")
            previous = parts.get((job.name, part))
            if previous is not None or prior is not None:
                if (previous is None or previous["verdict"] != "HOLD" or previous["seq"] != prior
                        or previous["camera"] != request.camera):
                    raise ValueError("only an explicit same-camera recheck of the latest HOLD is allowed")
            requests[key] = (part, request, prior)
            last_seq = request.seq
            pending = _Pending(part, request, at)
            if key in early:
                finish(at, "result_before_request")
        elif action == "result":
            result = Result.decode(_registers(event, RESULT_SIZE))
            channel, revision = event.get("channel"), event.get("revision")
            if channel == "shadow":
                diagnostics["shadow_result"] += 1
                continue
            key = (result.session, result.seq)
            if result.session != job.session:
                diagnostics["stale_result"] += 1
                continue
            if key in results:
                if type(revision) is int and results[key] == (result, revision, channel):
                    diagnostics["duplicate_result"] += 1
                else:
                    diagnostics["conflicting_result"] += 1
                    if pending is not None and key == (job.session, pending.request.seq):
                        pending.reason = "conflicting_result"
                continue
            if pending is None or key != (job.session, pending.request.seq):
                if result.seq > last_seq:
                    early.add(key)
                    diagnostics["future_result"] += 1
                else:
                    diagnostics["stale_result"] += 1
                continue
            results[key] = (result, revision, channel)
            pending.result = result
            pending.observed = at
            pending.tick = job.start + ((at - job.start + tick - 1) // tick) * tick
            pending.reason = _reason(job, pending, revision, channel)
        else:
            raise ValueError("unknown simulator event")

    advance(end, final=True)
    if pending is not None:
        finish(end, "trace_ended")
    if not attempts:
        raise ValueError("the trace contains no requests")
    return {
        "schema": "ovl-machine-review-report/1", "simulator_only": True,
        "deadline_us": budget, "tick_us": tick, "end_us": end,
        "final_counts": dict(Counter(row["verdict"] for row in parts.values())),
        "parts": list(parts.values()), "attempts": attempts, "diagnostics": dict(diagnostics),
    }


def _unique_fields(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("duplicate trace field")
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace", type=Path, help="local JSON job/request/recheck/result trace")
    parser.add_argument("--out", type=Path, required=True, help="new JSON report")
    args = parser.parse_args(argv)
    try:
        raw = args.trace.read_bytes()
        trace = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=_unique_fields)
        report = replay(trace)
        report["trace_sha256"] = hashlib.sha256(raw).hexdigest()
        with args.out.open("x", encoding="utf-8", newline="\n") as destination:
            json.dump(report, destination, indent=2, ensure_ascii=False, allow_nan=False)
            destination.write("\n")
    except (OSError, ValueError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
