"""Codex usage collector for a trusted, local Windows Armada installation."""
import argparse
import concurrent.futures
import ctypes
import hashlib
import http.client
import json
import os
import re
import sqlite3
import time
from datetime import datetime, timezone
from pathlib import Path

import sample


def now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def digest(key):
    return hashlib.sha256(key.encode()).hexdigest()[:24]


def password(path):
    """Use the launcher's existing current-user DPAPI blob. No credentials on argv or disk."""
    class Blob(ctypes.Structure):
        _fields_ = [("length", ctypes.c_uint32), ("data", ctypes.c_void_p)]
    encrypted = bytes.fromhex(path.read_text(encoding="utf-8-sig").strip())
    buf = ctypes.create_string_buffer(encrypted)
    src = Blob(len(encrypted), ctypes.addressof(buf))
    dest = Blob()
    if not ctypes.windll.crypt32.CryptUnprotectData(ctypes.byref(src), None, None, None,
                                                   None, 1, ctypes.byref(dest)):
        raise OSError("DPAPI")
    try:
        return ctypes.string_at(dest.data, dest.length).decode("utf-16-le")
    finally:
        ctypes.memset(dest.data, 0, dest.length)
        ctypes.windll.kernel32.LocalFree(ctypes.c_void_p(dest.data))


def api(port, path, data=None, token=None):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=55)
    try:
        headers = {"Content-Type": "application/json"}
        if token:
            headers["X-Token"] = token
        body = json.dumps(data).encode() if data is not None else None
        conn.request("POST" if body else "GET", "/api/v1/" + path, body, headers)
        res = conn.getresponse()
        if res.status in (401, 403):
            raise PermissionError()
        if res.status != 200:
            raise ConnectionError(res.status)
        return json.loads(res.read())
    finally:
        conn.close()


def collect(name, host, jobs, port, token):
    request = dict(repo=host["repo"], jobs=jobs)
    if name == "local":
        return sample.sample(request)
    if not re.fullmatch(r"hbr_[a-zA-Z0-9_-]+", name):
        raise ValueError("host")
    code = Path(sample.__file__).read_text(encoding="utf-8-sig")
    data = dict(executable=host["python"], arguments=["-I", "-B", "-c", code, json.dumps(request)],
                workingDirectory=host["repo"], timeoutMs=42000)
    response = api(port, "harbors/" + name + "/probe", data, token)
    if not response.get("Success"):
        raise RuntimeError("probe")
    return json.loads(response["StandardOutput"])


def specification(conf, m):
    paths = json.loads(m["owned_paths_json"] or "[]")
    for spec in conf.get("shards", []):
        if all(path in paths for path in spec["offline"]):
            return spec
    return None


def groups(db, conf):
    scope = (conf["tenant"], conf["user"], conf["vessel"])
    groups = {}
    for row in db.execute("""SELECT id,tenant_id,user_id,vessel_id,voyage_id,
            coalesce(captain_id,requested_captain_id) captain_id,status,
            dock_id,owned_paths_json,started_utc,assigned_utc,completed_utc,start_commit,
            last_update_utc,branch_name
            FROM missions WHERE tenant_id=? AND user_id=? AND vessel_id=?""", scope):
        m = dict(row)
        m.update(docks=[], spec=specification(conf, m), ask=False)
        groups[m["id"]] = m
    for d in db.execute("""SELECT id,worktree_path,branch_name,created_utc,harbor_id
            FROM docks WHERE tenant_id=? AND user_id=? AND vessel_id=? ORDER BY created_utc""", scope):
        mid = (d["branch_name"] or "").rsplit("/", 1)[-1]
        if mid in groups and d["worktree_path"]:
            groups[mid]["docks"].append(dict(d))
    for mid in conf.get("askErrors", []):
        row = db.execute("""SELECT a.id,a.tenant_id,a.user_id,a.captain_id,a.created_utc,
                   t.working_directory worktree_path,t.harbor_id
            FROM ask_messages a JOIN ask_threads t ON a.thread_id=t.id
            WHERE a.tenant_id=? AND a.user_id=? AND t.tenant_id=a.tenant_id AND t.user_id=a.user_id
            AND a.kind='Error' AND a.role='Assistant' AND a.id=? AND a.input_tokens IS NULL""",
                         (*scope[:2], mid)).fetchone()
        if row and row["worktree_path"] and not row["harbor_id"]:
            groups[mid] = dict(**row, ask=True, spec=None, status="Error", docks=[dict(row)],
                               completed_utc=row["created_utc"], vessel_id=None, dock_id=None)
    return [m for m in groups.values() if m["docks"] or m["status"] in ("Assigned", "InProgress")]


ACTIVE = {"Pending", "Assigned", "InProgress", "Testing", "Verifying"}


def plan(conf, m, state):
    spec = m["spec"]
    base = conf.get("bases", {}).get(m["id"]) or m.get("start_commit") or state.get("base")
    if base != state.get("base"):
        state.pop("git", None)
        state["base"] = base
    jobs = []
    for d in m["docks"]:
        key = d["id"]
        cursors = {k: v for k, v in state.get("sessions", {}).items() if v["dock"] == key}
        job = dict(key=key, id=m["id"], start=d["created_utc"], until=m["completed_utc"],
                   cwd=d["worktree_path"], ask=m["ask"], cursors=cursors)
        if spec and base and key == (m["dock_id"] or m["docks"][-1]["id"]):
            job.update(spec=spec, base=base, branch=d["branch_name"],
                       knownHead=state.get("git", {}).get("head"))
        jobs.append((d["harbor_id"] or "local", job))
    return jobs


def counters(s):
    return s["input"], s["cached"], s["output"]


def reconcile(db, m, sessions):
    """The native writer owns successful exits. Only fill settled holes, never edit its rows."""
    source = "chat" if m["ask"] else "mission"
    args = (m["tenant_id"], source, m["id"])
    native = db.execute("""SELECT input_tokens,cached_tokens,output_tokens FROM token_usage
        WHERE tenant_id=? AND source=? AND source_id=? AND id NOT GLOB 'tku_cm_*'""", args).fetchall()
    covered = [tuple(row) for row in native]
    if m["ask"] and sessions:
        s = sessions[0]
        if db.execute("""SELECT 1 FROM token_usage WHERE tenant_id=? AND source='chat'
              AND user_id=? AND input_tokens=? AND cached_tokens=? AND output_tokens=?
              AND id NOT GLOB 'tku_cm_*' AND abs(julianday(created_utc)-julianday(?)) < 0.02""",
                      (m["tenant_id"], m["user_id"], *counters(s), s["at"])).fetchone():
            covered.append(counters(s))
    total = tuple(sum(x) for x in zip(*(counters(s) for s in sessions)))
    all_covered = total in covered
    pending = []
    for s in sessions:
        key = "tku_cm_" + digest(m["id"] + ":" + s["sid"])
        if all_covered or counters(s) in covered:
            db.execute("DELETE FROM token_usage WHERE id=? AND tenant_id=? AND source=? AND source_id=?",
                       (key, *args))
            if not all_covered:
                covered.remove(counters(s))
        else:
            pending.append((key, s))
    if covered and not all_covered:
        # A different native total could overlap; prefer an incomplete historical figure to a double count.
        db.execute("""DELETE FROM token_usage WHERE id GLOB 'tku_cm_*' AND tenant_id=?
                      AND source=? AND source_id=?""", args)
        return False
    for key, s in pending:
        db.execute("""INSERT INTO token_usage (id,tenant_id,user_id,source,source_id,vessel_id,captain_id,
            harbor_id,model,runtime,input_tokens,cached_tokens,output_tokens,total_tokens,estimated,created_utc)
            VALUES (?,?,?,?,?,?,?,?,?,'Codex',?,?,?,?,0,?)
            ON CONFLICT(id) DO UPDATE SET input_tokens=excluded.input_tokens,cached_tokens=excluded.cached_tokens,
            output_tokens=excluded.output_tokens,total_tokens=excluded.total_tokens,created_utc=excluded.created_utc
            WHERE excluded.total_tokens>token_usage.total_tokens""",
                   (key, m["tenant_id"], m["user_id"], source, m["id"], m["vessel_id"], m["captain_id"],
                    s.get("harbor"), s["model"], *counters(s), s["input"] + s["output"], s["at"]))
    return True


def read_progress(path, state, stamp):
    # Read just new, complete lines. Never persist terminal text, paths or prompts.
    if not path.is_file():
        return
    pos = state.get("offset", 0)
    with path.open("rb") as log:
        log.seek(pos if path.stat().st_size >= pos else 0)
        for raw in log:
            if not raw.endswith(b"\n"):
                break
            state["offset"] = log.tell()
            if not raw.startswith(b"> "):
                continue
            line = raw[2:1300].decode("utf8", "replace").strip()
            if line == "Editing files" or re.search(r"checkpoint (?:pushed|verified)|已提交|已推送|回放通过", line, re.I):
                state["progress"] = stamp
            if re.search(r"\[ARMADA:PILOT:PASS\]\s+Case\d+\s+\S+|(?:capture|plugin|live (?:testing|validation)) (?:resumed|restored|is working)|插件已恢复|已恢复实测", line, re.I):
                state.pop("blocker", None)
                state["progress"] = stamp
            elif re.search(r"\[ARMADA:RESULT\] BLOCKED|\[ARMADA:BLOCKED\]|(?:still |remains? |is |currently )blocked\b|[仍已被]阻塞|无法加载插件|等待插件", line, re.I):
                state["blocker"] = "执行端报告阻塞，请查看日志"
                if re.search(r"plugin|ZW3D|插件|capture|Win32", line, re.I):
                    state["blocker"] = "执行端报告插件或实测受阻"


def record(m, state, items, stamp, directory):
    sessions = state.setdefault("sessions", {})
    failed = False
    for dock in m["docks"]:
        item = items.get(dock["id"])
        if not item or item.get("error"):
            failed = True
            continue
        for s in item["sessions"]:
            if not re.fullmatch("[a-f0-9]{24}", s["sid"]):
                raise ValueError("unrecognized session")
            i, c, o = counters(s)
            if not (0 <= c <= i < 2**55 and 0 <= o < 2**55):
                raise ValueError("counter range")
            previous = sessions.get(s["sid"])
            if previous and (previous["dock"] != dock["id"] or
                             previous["input"] + previous["output"] > i + o):
                failed = True
                continue
            sessions[s["sid"]] = dict(s, dock=dock["id"], harbor=dock["harbor_id"])
        stats = item.get("git")
        if stats and not stats.get("unchanged"):
            prev = state.get("git", {})
            if stats.get("added", 0) > prev.get("added", 0):
                state["acceptedAt"] = stamp
                state.pop("blocker", None)
            if prev or stats.get("offlineFiles") or stats.get("added"):
                state["progress"] = stamp
            state["git"] = stats
        if item.get("gitError"):
            failed = True
    if m["ask"]:
        return dict(stale=failed or not sessions, measuredUtc=stamp)
    if not re.fullmatch("msn_[a-zA-Z0-9_-]+", m["id"]):
        raise ValueError("mission")
    read_progress(directory / "logs" / "missions" / (m["id"] + ".log"), state, stamp)
    g = state.get("git", {})
    blocker = state.get("blocker")
    if m["status"] == "Blocked":
        phase = "blocked"
        blocker = "等待处理，检查任务说明与保留的工作目录"
    elif m["status"] not in ACTIVE:
        phase = "delivered" if m["status"] in ("WorkProduced", "Complete", "Testing", "Review") else "unknown"
        blocker = None
    elif m["status"] == "Assigned" or not m.get("started_utc"):
        phase = "setup"
    elif blocker:
        phase = "offline" if state.get("progress") and g.get("offlineFiles") else "blocked"
    else:
        phase = "live" if g.get("added") else "offline" if g.get("offlineFiles") else "working"
    if not failed:
        state["measured"] = stamp
    def count(key):
        return sum(s[key] for s in sessions.values()) if sessions and all(key in s for s in sessions.values()) else None
    newest = max(sessions.values(), key=lambda s: s["at"], default={})
    scope = "-".join(map(str, m["spec"]["range"])) if m["spec"] else None
    return dict(v=1, measuredUtc=state.get("measured", stamp), inputTokens=count("input"),
                cachedTokens=count("cached"), outputTokens=count("output"), attempts=len(sessions),
                requests=count("requests"), scope=scope, phase=phase, blocker=blocker,
                lastInput=newest.get("lastInput"), peakInput=max((s.get("peakInput", 0) for s in sessions.values()), default=None),
                instructionReads=count("instructionReads"), compactions=count("compactions"),
                lastProgressUtc=state.get("progress") or m["started_utc"],
                lastAcceptedUtc=state.get("acceptedAt"), head=g.get("head", "")[:10],
                stale=failed or (not sessions and phase != "setup") or bool(scope and not g and phase != "setup"),
                **{k: g.get(k) for k in ("offlineFiles", "added", "turnsAdded", "accepted",
                                         "pending", "duplicates", "missing", "invalid")})


def publish(db, m, payload):
    key = "evt_cm_" + digest(m["id"])
    db.execute("""INSERT INTO events(id,tenant_id,user_id,event_type,entity_type,entity_id,
                captain_id,mission_id,vessel_id,voyage_id,message,payload,created_utc)
                VALUES (?,?,?,'codex.meter','Mission',?,?,?,?,?,'Codex usage snapshot',?,?)
                ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,created_utc=excluded.created_utc,
                captain_id=excluded.captain_id WHERE events.event_type='codex.meter'
                AND events.mission_id=excluded.mission_id AND events.payload<>excluded.payload""",
               (key, m["tenant_id"], m["user_id"], m["id"], m["captain_id"], m["id"],
                m["vessel_id"], m["voyage_id"], json.dumps(payload, separators=(",", ":")), now()))


def cycle(db, conf, cache, directory, token, dry=False):
    tasks = groups(db, conf)
    batches = {}
    stamp = now()
    for m in tasks:
        state = cache.setdefault(m["id"], {})
        if m["status"] not in ACTIVE and state.get("final") == m["status"] and state.get("payload"):
            continue
        if state.pop("final", None):
            state.pop("payload", None)
        if m["status"] in ACTIVE:
            state.pop("retry", None)
            state.pop("failures", None)
        elif state.get("retry", 0) > time.time() and state.get("payload"):
            continue
        for host, job in plan(conf, m, state):
            if host in conf["hosts"]:
                batches.setdefault(host, []).append(job)
    results = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as workers:
        future = {workers.submit(collect, h, conf["hosts"][h], jobs[i:i+4], conf["port"], token): h
                  for h, jobs in batches.items() for i in range(0, len(jobs), 4)}
        for f, h in future.items():
            try:
                allowed = {j["key"] for j in batches[h]}
                for item in f.result():
                    if item.get("key") in allowed:
                        results[item["key"]] = item
            except PermissionError:
                raise
            except Exception as exc:
                print(now(), h, type(exc).__name__, flush=True)
    for m in tasks:
        state = cache[m["id"]]
        if state.get("final") != m["status"] and state.get("retry", 0) <= time.time():
            p = record(m, state, results, stamp, directory)
            state["payload"] = p
            if m["status"] not in ACTIVE:
                if p["stale"]:
                    state["failures"] = state.get("failures", 0) + 1
                    state["retry"] = time.time() + min(21600, 60 * 2 ** min(9, state["failures"]))
                else:
                    state["final"] = m["status"]
        p = state["payload"]
        if dry:
            print(m["id"], m["status"], len(state["sessions"]), p.get("inputTokens"), p.get("cachedTokens"),
                  p.get("outputTokens"), p.get("scope"), p.get("head"), p.get("added"),
                  p.get("invalid"), p.get("pending"), "stale" if p["stale"] else "ok")
            continue
        with db:
            if m["status"] not in ACTIVE and state["sessions"]:
                # Serialize with the native exit writer. Recheck every tick, including late native records.
                db.execute("BEGIN IMMEDIATE")
                if not reconcile(db, m, list(state["sessions"].values())):
                    p = dict(p, stale=True)
            if not m["ask"]:
                publish(db, m, p)
    return cache


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", required=True, type=Path)
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--once", action="store_true")
    args = parser.parse_args()
    conf = json.loads(args.config.read_text(encoding="utf-8-sig"))
    root = args.config.resolve().parent
    cache = root / "codex-meter-cache.json"
    if not args.dry_run:
        import msvcrt
        lock = (root / "codex-meter.lock").open("a+b")
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError:
            if args.once:
                raise RuntimeError("Collector already running")
            return
    db = sqlite3.connect((root / "armada.db").as_uri() + ("?mode=ro" if args.dry_run else "?mode=rw"),
                         uri=True, timeout=4)
    db.row_factory = sqlite3.Row
    state = json.loads(cache.read_text(encoding="utf8")) if cache.exists() else {}
    for item in state.values():
        if any(s.get("schema") != 2 for s in item.get("sessions", {}).values()):
            item.pop("final", None)
    token = None
    while True:
        try:
            api(conf["port"], "status/health")
            if not token:
                token = api(conf["port"], "authenticate", dict(email=conf["email"], tenantId=conf["tenant"],
                            password=password(root / "admin.dpapi")))["Token"]
            cycle(db, conf, state, root, token, args.dry_run)
            if not args.dry_run:
                tmp = cache.with_suffix(".tmp")
                tmp.write_text(json.dumps(state, separators=(",", ":")), encoding="utf8")
                tmp.replace(cache)
        except Exception as exc:
            if args.dry_run or args.once:
                raise
            print(now(), type(exc).__name__, flush=True)
            if isinstance(exc, PermissionError):
                token = None
            if isinstance(exc, ConnectionRefusedError):
                break
        if args.once or args.dry_run:
            break
        time.sleep(max(30, conf.get("interval", 60)))
    db.close()


if __name__ == "__main__":
    main()
