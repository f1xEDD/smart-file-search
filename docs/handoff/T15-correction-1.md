# T15 — correction 1: headless tests without the xUnit adapter (spec 001, T15)

Continue T15 from the current working tree (branch `feature/t15-desktop-shell`). Everything in
`docs/handoff/T15-task.md` stays in force; only the test infrastructure changes. Decision: ADR §61.

1. In `Directory.Packages.props` replace `Avalonia.Headless.XUnit` with `Avalonia.Headless` `[12.2.1]` (this is the
   only allowed package change) and make the same one-line replacement in `config/allowed-packages.txt` (allowed
   path for this correction; `DependencyPolicyTests` checks it). Remove any other reference to `Avalonia.Headless.XUnit`.
   Any file outside `docs/**` that only names the package (e.g. `NOTICE`, configs, csproj) may be updated for this
   rename without asking; `NOTICE` must list `Avalonia.Headless` with the same licence (MIT) as the other Avalonia packages.
2. `tests/SmartFileSearch.Desktop.Tests`: reference `Avalonia.Headless`; one shared `HeadlessUnitTestSession`
   (`HeadlessUnitTestSession.StartNew(typeof(App))` or an app builder with `UseHeadless(...)`) in an assembly-level
   fixture; plain xunit.v3 `[Fact]`; all UI work via `session.Dispatch(...)`; disable parallelization in this test
   assembly. Screenshots: `UseHeadlessDrawing = false` with Skia, `CaptureRenderedFrame()`.
3. Then implement the full T15 scope (ADR §54–§60) and the full verification and report from the packet.
4. If `Avalonia.Headless` also fails under xunit.v3 4.0.4, stop and report with the exact error.
