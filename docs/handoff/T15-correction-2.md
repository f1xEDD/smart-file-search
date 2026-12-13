# T15 — correction 2: review fixes (spec 001, T15)

Independent review: ACCEPT WITH MINOR FIXES. Fix all items below in the current working tree (branch
`feature/t15-desktop-shell`); `T15-task.md` scope and allowed paths stay in force. Decisions: ADR §62.

1. **Close during startup.** In `App.axaml.cs` `Closing`, cancel `InitializeCommand` (and any other cancellable
   pending work) before awaiting `FinishPendingWorkAsync`, so closing during init does not freeze the window. Test it.
2. **Dates (ADR §62).** Sidebar times/dates via patterns from `.resx`: RU `HH:mm` / `dd.MM`, EN `h:mm tt` / `M/d`,
   formatted with the UI culture; "Yest."/"Вчера" stays a word. Inject a clock (e.g. `TimeProvider`) into the
   document row formatting so tests do not depend on `DateTime.Today` (fixes the midnight flake). Update tests.
3. **Focus ring (ADR §62).** Opaque Accent 2 px ring; on the selected AccentFill row — white. Add Ring as a
   non-text pair (≥ 3:1) to the contrast test against Content, Side/SideSolid (over Desk), GroupedBg, and white vs
   AccentFill.
4. **Status banner.** Clear `StatusKey` on page navigation and add a dismiss button (tooltip + localized
   `AutomationProperties.Name`). Test.
5. **Missing tests.** Saved `Theme=System` → OS theme via the VM seam (e.g. `SetSystemTheme(Dark)`); `Language=System`
   → RU/EN as a testable function (ru-RU → Ru, en-US/de-DE → En).
6. **Overflow check at 960 px.** Replace the always-true scroll check with a real one: content `DesiredSize.Width` fits
   the viewport, and no visible `TextBlock` in the sidebar/toolbar is trimmed except those designed to ellipsize.
7. **Text wrapping.** Remove the global `TextBlock { TextWrapping=Wrap }`; wrap only content text classes. Sidebar
   names and subtitles: single line with ellipsis (as in the mockup).
8. **Test data location.** Desktop.Tests data under `Path.GetTempPath()` with cleanup; screenshots stay in
   `artifacts/t15-screenshots/` (regenerate them).

Verification as in `T15-task.md` §5 (Release build 0 warnings, full `dotnet test`, eval SHA, Desktop.Tests ≤ 60 s,
screenshots). Report per item: file:line + test name; commands with exit codes; per-project counts.
