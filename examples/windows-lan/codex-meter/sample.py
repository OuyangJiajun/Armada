"""Read-only, host-local sampling. Only counters and commit identifiers leave the host."""
import hashlib
import json
import os
import re
import subprocess
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path


def utc(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone(timezone.utc)


def norm(path):
    return os.path.normcase(os.path.normpath(path))


def identity(stream, job):
    """Match both exec's private worktree and Armada's launch envelope, never a model name alone."""
    meta = json.loads(stream.readline(2_000_000)).get("payload", {})
    if meta.get("source") != "exec" or norm(meta.get("cwd", "")) != norm(job["cwd"]):
        return None
    if job.get("ask") and abs((utc(meta["timestamp"]) - utc(job["start"])).total_seconds()) > 30:
        return None
    for _ in range(64):
        line = stream.readline(2_000_000)
        if not line:
            return None
        record = json.loads(line)
        if record["type"] == "token_usage_record":
            break
        p = record.get("payload", {})
        if p.get("role") != "user":
            continue
        for part in p.get("content", []):
            body = part.get("text", "")
            if job.get("ask"):
                ok = body.startswith('You are an AI captain in Armada\'s "Ask Armada" chat.')
            else:
                ok = ("Armada-Mission-Id: " + job["id"]) in body.splitlines() or (
                    body.startswith("Role: ") and "Use the injected AGENTS.override.md" in body
                    and ("armada:end:" + job["id"] + " comment.") in body)
            if ok:
                return meta["timestamp"]
    return None


def usage(file, job, old):
    # Parse a complete record only once. A partial JSON line is retried on the next tick.
    sid = hashlib.sha256(file.name.encode()).hexdigest()[:24]
    result = dict(old.get(sid, {}))
    with file.open("rb") as h:
        if result.get("schema") != 2 or file.stat().st_size < result.get("offset", 0):
            when = identity(h, job)
            if not when:
                return None
            result = dict(sid=sid, start=when, offset=0, requests=0, schema=2,
                          instructionReads=0, compactions=0, peakInput=0, lastInput=None)
        h.seek(result["offset"])
        for line in h:
            if not line.endswith(b"\n"):
                break
            result["offset"] = h.tell()
            if b'"compacted"' in line[:140] and json.loads(line).get("type") == "compacted":
                result["compactions"] += 1
            if b'"response_item"' in line[:140] and b"agents.override.md" in line.lower():
                tool = json.loads(line).get("payload", {})
                if tool.get("type") in ("custom_tool_call", "function_call"):
                    command = tool.get("input") or tool.get("arguments")
                    if isinstance(command, str) and re.search(
                            r"(?i)\b(?:Get-Content|cat|type|read_text|readfile(?:sync)?|open)\b.{0,220}agents\.override\.md", command):
                        result["instructionReads"] += 1
            if b'"token_usage_record"' not in line[:140]:
                continue
            rec = json.loads(line)
            if rec.get("type") != "token_usage_record":
                continue
            p = rec["payload"]
            counts = p.get("thread_token_usage")
            if not counts:
                continue
            i, c, o = [counts[k] for k in ("input_tokens", "cached_input_tokens", "output_tokens")]
            if not (0 <= c <= i and o >= 0 and i + o == counts["total_tokens"]):
                raise ValueError("invalid counters")
            # thread_token_usage includes compactions. Never sum these cumulative values.
            if result.get("input", 0) + result.get("output", 0) >= i + o:
                continue
            current = (p.get("usage") or {}).get("input_tokens")
            if type(current) is int and 0 <= current <= i:
                result.update(lastInput=current, peakInput=max(result["peakInput"], current))
            result.update(input=i, cached=c, output=o, requests=result["requests"] + 1,
                          at=rec["timestamp"], model=p["model"], offset=h.tell())
    return result if result["requests"] else None


def sessions(job, root):
    first = utc(job["start"]).astimezone().date() - timedelta(days=1)
    last = utc(job.get("until") or datetime.now(timezone.utc).isoformat()).astimezone().date() + timedelta(days=1)
    matches = []
    while first <= last:
        for file in (root / first.strftime("%Y/%m/%d")).glob("rollout-*.jsonl"):
            try:
                found = usage(file, job, job.get("cursors", {}))
                if found:
                    matches.append(found)
            except (OSError, KeyError, TypeError, ValueError):
                continue
        first += timedelta(days=1)
    if job.get("ask") and len(matches) > 1:
        raise ValueError("ambiguous Ask")
    return matches


def git(root, *args):
    p = subprocess.run(["git", "--no-optional-locks", "-c", "core.fsmonitor=false", "-C", root, *args],
                       stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                       timeout=18, check=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    return p.stdout.decode("utf-8-sig")


def check(rows, low, high):
    """Independent per-shard ledger checks. Do not turn a pending case into an acceptance."""
    expected = {"Case" + str(i) for i in range(low, high + 1)}
    seen, valid, duplicates = set(), {}, set()
    invalid = 0
    for line in rows.splitlines():
        if not line.strip():
            continue
        try:
            row = json.loads(line)
            case = row["case_id"]
            if case not in expected:
                raise ValueError()
            if case in seen:
                duplicates.add(case)
                valid.pop(case, None)
                continue
            seen.add(case)
            status = row["status"]
            if status not in ("accepted", "pending", "test_overlap", "unsuitable"):
                raise ValueError()
            if status == "accepted" and not (row.get("evidence") and row.get("version") and
                                               type(row.get("turns")) is int and row["turns"] > 0):
                raise ValueError()
            valid[case] = row
        except (KeyError, ValueError, TypeError):
            invalid += 1
    return valid, dict(duplicates=len(duplicates), missing=len(expected - seen), invalid=invalid)


def production(job, root):
    spec = job["spec"]
    base, branch = job["base"], job["branch"]
    if not re.fullmatch("[a-f0-9]{40,64}", base) or not re.fullmatch(r"armada/[a-zA-Z0-9_./-]+", branch):
        raise ValueError("unexpected revision")
    ref = "refs/heads/" + branch
    try:
        head = git(root, "rev-parse", "--verify", ref).strip()
    except subprocess.CalledProcessError:
        head = git(root, "rev-parse", "--verify", "refs/remotes/origin/" + branch).strip()
    if not re.fullmatch("[a-f0-9]{40,64}", head):
        raise ValueError("invalid git head")
    if head == job.get("knownHead"):
        return {"unchanged": True}
    git(root, "merge-base", "--is-ancestor", base, head)
    path = spec["ledger"]
    low, high = spec["range"]
    old = {}
    if git(root, "ls-tree", "--name-only", base, "--", path).strip():
        old, errors = check(git(root, "show", base + ":" + path), low, high)
        if any(errors.values()):
            raise ValueError("unreliable baseline")
    if not git(root, "ls-tree", "--name-only", head, "--", path).strip():
        if old:
            raise ValueError("ledger removed")
        return dict(head=head, phase="setup")
    new, stats = check(git(root, "show", head + ":" + path), low, high)
    diff = git(root, "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--diff-filter=AM", "--name-only",
               "-z", base, head, "--", spec["training"], *spec["offline"]).split("\x00")
    training = {p[len(spec["training"]):].split("/")[0] for p in diff if p.startswith(spec["training"])}
    offline = sum(1 for p in diff if p.startswith(tuple(spec["offline"])))
    accepted = {k for k, v in new.items() if v["status"] == "accepted"}
    before = {k for k, v in old.items() if v["status"] == "accepted"}
    added = accepted - before
    conflict = {k for k in added if k in old and old[k]["status"] != "pending"}
    stats["invalid"] += len(before - accepted) + len((added - training) | conflict)
    verified = added.intersection(training) - conflict
    return dict(head=head, offlineFiles=offline, added=len(verified),
                turnsAdded=sum(new[k]["turns"] for k in verified), accepted=len(accepted),
                pending=sum(v["status"] == "pending" for v in new.values()), **stats)


def sample(request):
    root = Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex") / "sessions"
    result = []
    for job in request["jobs"]:
        item = dict(key=job["key"])
        try:
            item["sessions"] = sessions(job, root)
        except (ValueError, OSError):
            item["error"] = "session"
        if job.get("spec") and job.get("base"):
            try:
                item["git"] = production(job, request["repo"])
            except (OSError, ValueError, subprocess.SubprocessError):
                item["gitError"] = True
        result.append(item)
    return result


if __name__ == "__main__":
    print(json.dumps(sample(json.loads(sys.argv[1])), separators=(",", ":")))
