"""Self-contained tests. No live DB, login, Harbor, agent or user repository."""
import json
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import unittest

import monitor
import sample


class MeterTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def test_tail_and_identity(self):
        stamp = "2026-03-01T18:00:00Z"
        path = self.root / "rollout-test.jsonl"
        job = dict(cwd="dock", id="msn_test")
        def line(kind, **fields):
            return (json.dumps(dict(type=kind, timestamp=stamp, payload=fields)) + "\n").encode()
        def tick(n):
            return line("token_usage_record", model="model", usage=dict(input_tokens=n),
                        thread_token_usage=dict(input_tokens=n, cached_input_tokens=8,
                                                output_tokens=2, total_tokens=n + 2))
        path.write_bytes(line("session_meta", timestamp=stamp, source="exec", cwd="dock") +
                         line("response_item", role="user", content=[dict(text="Armada-Mission-Id: msn_test")]) +
                         line("response_item", type="custom_tool_call", input="Get-Content AGENTS.override.md") +
                         tick(10) + tick(10) + line("compacted") + tick(18)[:-1])
        self.assertIsNone(sample.usage(path, dict(job, id="msn_test_extra"), {}))
        self.assertIsNone(sample.usage(path, dict(job, cwd="other"), {}))
        first = sample.usage(path, job, {})
        self.assertEqual((10, 8, 2), monitor.counters(first))
        self.assertEqual((1, 1, 1), (first["requests"], first["instructionReads"], first["compactions"]))
        with path.open("ab") as output:
            output.write(b"\n")
        last = sample.usage(path, job, {first["sid"]: first})
        self.assertEqual((18, 8, 2), monitor.counters(last))
        self.assertEqual((2, 1, 18), (last["requests"], last["instructionReads"], last["peakInput"]))
        self.assertEqual(last, sample.usage(path, job, {last["sid"]: last}))

    def test_duplicate_and_missing_cases_are_not_acceptances(self):
        row = dict(case_id="Case1", status="accepted", version="V1", evidence="file", turns=2)
        lines = [row, row, dict(row, case_id="Case2", turns=0), dict(row, case_id="Case6")]
        valid, counts = sample.check("\n".join(map(json.dumps, lines)), 1, 3)
        self.assertFalse(valid)
        self.assertEqual(dict(duplicates=1, invalid=2, missing=1), counts)

    def test_only_new_committed_and_backed_cases(self):
        root = self.root
        def git(*args):
            return subprocess.check_output(["git", "-C", str(root), "-c", "user.name=Test",
                    "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
                    "-c", "core.hooksPath=disabled", *args], stderr=subprocess.DEVNULL).decode().strip()
        def write(rows):
            (root / "ledger").write_text("\n".join(map(json.dumps, rows)), encoding="utf8")
        git("init", "-b", "armada/test/m")
        row = dict(case_id="Case1", status="accepted", version=1, evidence="e", turns=4)
        write([row, dict(case_id="Case2", status="pending"), dict(case_id="Case3", status="pending")])
        git("add", "ledger")
        git("commit", "-m", "base")
        job = dict(base=git("rev-parse", "HEAD"), branch="armada/test/m",
                   spec=dict(ledger="ledger", range=[1, 3], training="data/", offline=["ledger"]))
        write([row, dict(row, case_id="Case2"), dict(row, case_id="Case3")])
        self.assertEqual(0, sample.production(job, root)["added"])
        (root / "data/Case2").mkdir(parents=True)
        (root / "data/Case2/a").write_text("a")
        git("add", "data", "ledger")
        git("commit", "-m", "next")
        result = sample.production(job, root)
        self.assertEqual((1, 4, 1), (result["added"], result["turnsAdded"], result["invalid"]))
        self.assertEqual({"unchanged": True}, sample.production(dict(job, knownHead=result["head"]), root))

    def test_reconcile_native_and_retry(self):
        db = sqlite3.connect(":memory:")
        self.addCleanup(db.close)
        db.execute("""CREATE TABLE token_usage(id TEXT PRIMARY KEY, tenant_id, user_id, source, source_id,
                    vessel_id, captain_id, harbor_id, model, runtime, input_tokens, cached_tokens,
                    output_tokens, total_tokens, estimated, created_utc)""")
        m = dict(ask=False, tenant_id="t", user_id="u", id="m", vessel_id="v", captain_id="c")
        s = dict(sid="a", input=120, output=30, cached=110, at=monitor.now(), model="test")
        sessions = [s, dict(s, sid="b", input=140)]
        def total():
            return db.execute("SELECT count(*),sum(total_tokens) FROM token_usage").fetchone()
        for _ in range(2):
            self.assertTrue(monitor.reconcile(db, m, sessions))
            self.assertEqual((2, 320), total())
        db.execute("""INSERT INTO token_usage(id,tenant_id,source,source_id,input_tokens,cached_tokens,
                    output_tokens,total_tokens) VALUES('native','t','mission','m',140,110,30,170)""")
        self.assertTrue(monitor.reconcile(db, m, sessions))
        self.assertEqual((2, 320), total())
        db.execute("UPDATE token_usage SET input_tokens=260,cached_tokens=220,output_tokens=60,total_tokens=320 WHERE id='native'")
        self.assertTrue(monitor.reconcile(db, m, sessions))
        self.assertEqual((1, 320), total())
        db.execute("UPDATE token_usage SET total_tokens=123, input_tokens=63 WHERE id='native'")
        self.assertFalse(monitor.reconcile(db, m, sessions))
        self.assertEqual((1, 123), total())

    def test_offline_progress_and_disconnection(self):
        job = dict(id="msn_test", status="InProgress", started_utc=monitor.now(), ask=False,
                   spec={"range":[1,2]}, docks=[dict(id="d", harbor_id="h")])
        entry = dict(key="d", git=dict(head="abc", offlineFiles=1, added=0), sessions=[
                     dict(sid="a"*24, at=monitor.now(), input=50, cached=40, output=5, requests=1)])
        state = {}
        report = monitor.record(job, state, {"d":entry}, monitor.now(), self.root)
        self.assertEqual("offline", report["phase"])
        self.assertFalse(report["stale"])
        stale = monitor.record(job, state, {}, "2026-01-02T01:02:03Z", self.root)
        self.assertTrue(stale["stale"])
        self.assertEqual((50, report["measuredUtc"]), (stale["inputTokens"], stale["measuredUtc"]))


if __name__ == "__main__":
    unittest.main()
