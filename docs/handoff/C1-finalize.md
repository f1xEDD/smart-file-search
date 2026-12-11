# Checkpoint C1 — finalize (no calibration)

User decision 2026-12-11: C1 accepted. All §10 thresholds are met except class `typo` R@10 = 0.944 (< 0.95), which is
recorded as a known exception (cross-language typo + translation, `typo-05`; backlog). No further tuning.

Tasks (branch `feature/c1-calibration`, uncommitted iteration 2+3 work stays as is; do not edit docs/**; no commit):
1. Regenerate `tests/quality/baseline.json` from the current code (incl. P@5norm and per-query first-relevant ranks).
2. Verify Windows/Linux byte-identical eval JSON in Docker (`mcr.microsoft.com/dotnet/sdk:10.0`), same procedure as T9.
3. `dotnet build -c Release -warnaserror` 0 warnings; all tests pass; `sfs eval --baseline tests/quality/baseline.json`
   shows zero deltas.
Report: commands with exit codes, test counts, eval JSON SHA-256 on both platforms.
