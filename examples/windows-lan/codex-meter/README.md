# Codex mission metering on a Windows LAN

Use this optional collector with one trusted local Admiral, its SQLite database and enrolled Windows workers. It runs separately from the dashboard. It never calls a model or changes a checkout. The dashboard reads the latest event for each mission. Keep **Codex Watch** open for browser alerts.

## Installation

1. Use a Windows account with access to the launcher's current-user DPAPI file, Python 3.11 or later, Git and the local Armada database. The collector expects the admin password as a hex-encoded DPAPI blob of UTF-16LE bytes in `admin.dpapi`. It authenticates only to the loopback Admiral. Keep the state directory private.
2. Copy `monitor.py` and `sample.py` together into an administrator-controlled directory outside the managed repository. Store `codex-meter.json` beside `armada.db`. Use the actual tenant, user, vessel and allowed Harbor IDs, trusted absolute Python paths, and repository paths already approved for each worker. Never source configuration or executable paths from a mission.
3. Run `py -B monitor.py --config C:\Armada\state\codex-meter.json --dry-run` to preview matches. This uses the authenticated Harbor probe, which creates normal audit events. Back up SQLite with its online backup API before the first write. Run again with `--once` to reconcile, or without a mode flag to sample continuously. Start the collector after loopback health succeeds. A per-state file lock prevents duplicate writers.
4. Run `py -B -m unittest -v test_meter` for isolated tests. They use temporary data and a disposable Git repository.

```json
{
  "port": 7890,
  "tenant": "default",
  "user": "default",
  "email": "admin@armada",
  "interval": 60,
  "vessel": "vsl_example",
  "hosts": {
    "local": { "repo": "C:/Projects/Example" },
    "hbr_example": { "repo": "D:/Projects/Example", "python": "C:/Python313/python.exe" }
  },
  "bases": {},
  "askErrors": [],
  "shards": [
    {
      "range": [1, 10],
      "ledger": "report/1-10/results.jsonl",
      "offline": ["Data/teachers/batch_1_10/", "report/1-10/"],
      "training": "Data/TrainData/"
    }
  ]
}
```

## Measurement and safeguards

- The worker reads Codex execution records under the current user's sessions directory. Matching requires the exact mission trailer and dock path. Only session hashes, offsets, counters, times, model and Git statistics return. Each session contributes its latest cumulative count once. A new launch of the same mission can contribute a separate session.
- Live snapshots use one `codex.meter` event per mission. Once a run stops, the collector fills missing `token_usage` records with deterministic `tku_cm_` IDs. It checks for native records again each cycle, removes its own duplicates and flags conflicting totals. Original rows are never rewritten. Only explicitly listed local Ask assistant errors with one unique launch match qualify. Missing readings stay unknown.
- Compare uncached input plus output across similar tasks. Cached input is already in total input. The comparison excludes cache hits and has no fixed mapping to paid subscription limits. Instruction reads are estimated from recognizable file-reading commands. Peak input includes the cached prefix.
- Shards match the mission's exact owned paths. Use `bases` to map a continuation mission ID to the full handoff commit if the agent fast-forwards after launch. Otherwise the mission's recorded starting commit is used. The local branch on the executing host is preferred over its tracking ref. No fetch or push occurs. Ledger checks cover the configured Case range, duplicate IDs, missing rows and required fields. New accepted cases must also have corresponding training-file changes. This is a committed progress signal. Real CAD validation and integration remain separate.
- The collector leaves task state alone. Browser budgets are per mission, stored locally and alert only. The default is 500,000 comparison tokens. Set zero to disable. The 15-minute progress warning looks for edit activity or a commit even if the log keeps scrolling.

## Opt-in controls for new launches

Set these in the Admiral process environment and deploy the matching Worker build. Existing sessions keep their launch arguments.

| Variable | Value and effect |
| --- | --- |
| `ARMADA_CODEX_PILOT_VESSEL` | An exact vessel ID. Owned teacher batches receive a requirement to complete one real case with evidence on that host before live batch work. The instruction allows offline work when validation is unavailable. |
| `ARMADA_CODEX_OUTPUT_VESSEL` and `ARMADA_CODEX_TOOL_OUTPUT_TOKENS` | An exact vessel ID and a number from 1024 to 32768. The host passes the per-result history budget to Codex. For example use 4096 and redirect long logs to a file for targeted inspection. |
| `ARMADA_CODEX_IDLE_VESSEL` and `ARMADA_CODEX_IDLE_HOLD_MINUTES` | An exact vessel ID and 15 to 1440 minutes. A tracked Codex task with prior output, a dedicated mission branch and no outstanding tool must be silent for at least this long and satisfy the existing stall threshold. A confirmed stop puts the mission in Blocked and retains the whole dock, including uncommitted files. Restart with the original captain and host. The branch is checked before use. No WIP commit or push is generated by this hold. |

An explicit maximum runtime, stage limit or operator cancellation has its own rules. A pilot instruction does not independently enforce a CAD gate. Inspect the evidence before accepting a batch.
