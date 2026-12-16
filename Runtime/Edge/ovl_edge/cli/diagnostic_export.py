"""Preview, approve and record expiry of a local industrial diagnosis summary."""

import argparse
import hashlib
import hmac
import json
import math
import os
import re
import stat
from datetime import datetime, timezone
from pathlib import Path

PAYLOAD_NAME = "diagnostic-summary.json"
EXPIRY_NAME = "diagnostic-expiry.json"
PAYLOAD_SCHEMA = "ovl-edge-diagnostic-summary-v1"
EXPIRY_SCHEMA = "ovl-edge-diagnostic-expiry-v1"
MAX_INPUT_BYTES = 16 * 1024 * 1024
MAX_OUTPUT_BYTES = 4096
CASE_COUNTS = ("MissedParts", "FalseAlarmParts", "ReinspectionParts")
OUTCOMES = ("applied_verdict", "hold", "unknown", "error", "timeout", "frame_hash_mismatch")
EXCLUDED = (
    "images and masks",
    "paths, names and operator details",
    "source and model hashes",
    "per-capture and per-request records",
    "timings, logs and free text",
    "all other input fields",
)


class DiagnosticError(ValueError):
    """A fixed diagnostic that is safe to show at the CLI boundary."""


def _utc_now():
    return datetime.now(timezone.utc)


def _utc_text(value):
    return value.isoformat(timespec="seconds").replace("+00:00", "Z")


def _timestamp(value):
    if isinstance(value, str) and re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", value):
        try:
            return datetime.fromisoformat(value[:-1] + "+00:00")
        except ValueError:
            pass
    raise DiagnosticError("use a valid UTC timestamp in YYYY-MM-DDTHH:MM:SSZ form")


def _canonical(document):
    return (json.dumps(document, sort_keys=True, indent=2, allow_nan=False) + "\n").encode("utf-8")


def _sha256(data):
    return hashlib.sha256(data).hexdigest()


def _check_approval(given, expected):
    if not re.fullmatch(r"[0-9a-f]{64}", given) or not hmac.compare_digest(given, expected):
        raise DiagnosticError("approval digest does not match")


def _unique_object(entries):
    result = dict(entries)
    if len(result) != len(entries):
        raise DiagnosticError("duplicate JSON key")
    return result


def _finite_float(value):
    number = float(value)
    if not math.isfinite(number):
        raise DiagnosticError("JSON contains a non-finite number")
    return number


def _decode(data):
    document = json.loads(data.decode("utf-8-sig"), object_pairs_hook=_unique_object,
                          parse_float=_finite_float, parse_constant=_finite_float)
    if not isinstance(document, dict):
        raise DiagnosticError("expected a JSON object")
    return document


def _regular(info, kind):
    if (stat.S_IFMT(info.st_mode) != kind
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or (kind == stat.S_IFREG and info.st_nlink != 1)):
        raise DiagnosticError("expected a regular local path without links or reparse points")


def _local_path(path):
    path = path.absolute()
    if os.name == "nt":
        import ctypes

        if not re.fullmatch(r"[a-zA-Z]:", path.drive) or any(":" in part for part in path.parts[1:]):
            raise DiagnosticError("use a local drive path without alternate streams")
        drive_remote = 4  # Win32 DRIVE_REMOTE, including drives mapped to a share.
        if ctypes.windll.kernel32.GetDriveTypeW(path.anchor) == drive_remote:
            raise DiagnosticError("use a local drive path")
    elif path.anchor != "/":
        raise DiagnosticError("use a local path")
    if ".." in path.parts:
        raise DiagnosticError("use a path without parent traversal")
    for parent in reversed(path.parents):
        _regular(parent.lstat(), stat.S_IFDIR)
    return path


def _read(path, limit):
    before = path.lstat()
    _regular(before, stat.S_IFREG)
    if before.st_size > limit:
        raise DiagnosticError("JSON file exceeds the size limit")
    with path.open("rb") as file:
        current = os.fstat(file.fileno())
        _regular(current, stat.S_IFREG)
        if not os.path.samestat(before, current):
            raise DiagnosticError("JSON file changed during reading")
        data = file.read(limit + 1)
        after = os.fstat(file.fileno())
        _regular(after, stat.S_IFREG)
    if len(data) > limit:
        raise DiagnosticError("JSON file exceeds the size limit")
    if len(data) != before.st_size or before.st_mtime_ns != after.st_mtime_ns or after.st_size != before.st_size:
        raise DiagnosticError("JSON file changed during reading")
    return data


def _count(value):
    if type(value) is not int or not 0 <= value < 2**63:
        raise DiagnosticError("expected a nonnegative integer count")
    return value


def _case_counts(document, capture_count):
    return {
        "capture_count": capture_count,
        **{side: {key: _count(document[side][key]) for key in CASE_COUNTS} for side in ("Left", "Right")},
    }


def _case_summary(document):
    if document["Schema"] != "c3d-cases-v1" or not isinstance(document["Captures"], list):
        raise DiagnosticError("expected a G08 case report")
    return _case_counts(document, len(document["Captures"]))


def _sim_summary(document):
    request_rows = _count(document["request_rows"])
    outcomes = {key: _count(document["outcomes"][key]) for key in OUTCOMES}
    if sum(outcomes.values()) != request_rows:
        raise DiagnosticError("simulator outcome counts do not match request rows")
    return {"request_rows": request_rows, "outcomes": outcomes}


def _read_inputs(cases, sim):
    summaries = {}
    binding = {}
    for key, path in (("cases", cases), ("sim", sim)):
        if path is None:
            continue
        path = _local_path(path)
        source_bytes = _read(path, MAX_INPUT_BYTES)
        source = _decode(source_bytes)
        if key == "cases":
            summaries[key] = _case_summary(source)
        else:
            if source["scope"] != "saved simulator observations":
                raise DiagnosticError("expected a saved simulator observation report")
            summaries[key] = _sim_summary(source)
        binding[key] = {"path": str(path), "digest": _sha256(source_bytes)}
    if not summaries:
        raise DiagnosticError("select at least one --cases or --sim report")
    return summaries, binding


def _write_new(path, data):
    with path.open("xb") as output:
        output.write(data)


def _preview_or_export(args, clock):
    expires_at = _timestamp(args.expires_at)
    summaries, binding = _read_inputs(args.cases, args.sim)
    payload = {"schema": PAYLOAD_SCHEMA, "expires_at": _utc_text(expires_at), **summaries}
    approval = _sha256(_canonical({"payload": payload, "input_binding": binding}))
    if clock() >= expires_at:
        raise DiagnosticError("the expiry time must be in the future")
    if args.command == "preview":
        return {"payload": payload, "excluded": EXCLUDED, "preview_sha256": approval}
    _check_approval(args.approve, approval)
    directory = _local_path(args.out)
    payload_bytes = _canonical(payload)
    directory.mkdir()
    _write_new(directory / PAYLOAD_NAME, payload_bytes)
    return {"state": "active", "expires_at": payload["expires_at"], "payload_sha256": _sha256(payload_bytes)}


def _read_payload(directory):
    _regular(directory.lstat(), stat.S_IFDIR)
    if any(file.name not in (PAYLOAD_NAME, EXPIRY_NAME) for file in directory.iterdir()):
        raise DiagnosticError("expected a dedicated diagnostic export directory")
    data = _read(directory / PAYLOAD_NAME, MAX_OUTPUT_BYTES)
    payload = _decode(data)
    if payload.get("schema") != PAYLOAD_SCHEMA or not ("cases" in payload or "sim" in payload):
        raise DiagnosticError("invalid diagnostic export schema")
    expires_at = _timestamp(payload["expires_at"])
    expected = {"schema": PAYLOAD_SCHEMA, "expires_at": _utc_text(expires_at)}
    if "cases" in payload:
        cases = payload["cases"]
        expected["cases"] = _case_counts(cases, _count(cases["capture_count"]))
    if "sim" in payload:
        expected["sim"] = _sim_summary(payload["sim"])
    if data != _canonical(expected):
        raise DiagnosticError("diagnostic export differs from its canonical form")
    return expires_at, _sha256(data)


def _expiry_record(digest, expired_at):
    return {"schema": EXPIRY_SCHEMA, "payload_sha256": digest, "expired_at": _utc_text(expired_at)}


def _read_expiry(path, digest, expires_at, clock):
    try:
        data = _read(path, MAX_OUTPUT_BYTES)
    except FileNotFoundError:
        return None
    recorded_at = _timestamp(_decode(data)["expired_at"])
    if not expires_at <= recorded_at <= clock() or data != _canonical(_expiry_record(digest, recorded_at)):
        raise DiagnosticError("invalid diagnostic expiry record")
    return _utc_text(recorded_at)


def _status_or_expire(args, clock):
    directory = _local_path(args.directory)
    expires_at, digest = _read_payload(directory)
    receipt = directory / EXPIRY_NAME
    recorded_at = _read_expiry(receipt, digest, expires_at, clock)
    now = clock()
    result = {"state": "active", "expires_at": _utc_text(expires_at), "payload_sha256": digest}
    if args.command == "expire":
        _check_approval(args.approve, digest)
        if now < expires_at:
            raise DiagnosticError("the export has not reached its expiry time")
        if recorded_at is None:
            try:
                _write_new(receipt, _canonical(_expiry_record(digest, now)))
                recorded_at = _utc_text(now)
            except FileExistsError:
                recorded_at = _read_expiry(receipt, digest, expires_at, clock)
                if recorded_at is None:
                    raise DiagnosticError("diagnostic expiry record changed during reading")
    if recorded_at is not None:
        result.update(state="expired", expired_at=recorded_at)
    elif now >= expires_at:
        result["state"] = "expired_pending_record"
    return result


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        self.exit(2, "diagnostic_export: invalid command arguments\n")


def main(argv=None, *, clock=_utc_now):
    parser = _Parser(prog="diagnostic_export", description=__doc__, allow_abbrev=False)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("preview", "export"):
        sub = commands.add_parser(command, allow_abbrev=False)
        sub.add_argument("--cases", type=Path, help="saved G08 case report")
        sub.add_argument("--sim", type=Path, help="saved H04 simulator summary")
        sub.add_argument("--expires-at", required=True, help="UTC, YYYY-MM-DDTHH:MM:SSZ")
        if command == "export":
            sub.add_argument("--approve", required=True, help="preview SHA-256")
            sub.add_argument("--out", required=True, type=Path, help="new dedicated directory")
    for command in ("status", "expire"):
        sub = commands.add_parser(command, allow_abbrev=False)
        sub.add_argument("directory", type=Path, help="dedicated export directory")
        if command == "expire":
            sub.add_argument("--approve", required=True, help="sanitized payload SHA-256")
    args = parser.parse_args(argv)
    try:
        if args.command in ("preview", "export"):
            result = _preview_or_export(args, clock)
        else:
            result = _status_or_expire(args, clock)
    except DiagnosticError as error:
        parser.exit(2, f"diagnostic_export: {error}\n")
    except (OSError, ValueError, KeyError, TypeError, RecursionError):
        parser.exit(2, "diagnostic_export: invalid or inaccessible diagnostic file or directory\n")
    print(_canonical(result).decode("utf-8"), end="")


if __name__ == "__main__":
    main()
