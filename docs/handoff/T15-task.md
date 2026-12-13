# T15 — Desktop shell (spec 001, T15)

Risk M. Spec §2 (Desktop UI), §11 VIS-01…VIS-12 (only what the shell can show now), NFR-5, NFR-8, AC-16 (UI language
switch), AC-20. Decisions: ADR §54–§60 — read them first. Mockup notes: `docs/design/T14-ui-mockup.md` (screens,
decisions 1–9). Branch `feature/t15-desktop-shell` (already created from main). Do not edit `docs/**`, do not commit.
Offline, no AI/ML. No new packages beyond `Directory.Packages.props` (Avalonia.Headless.XUnit, Microsoft.Extensions.Hosting
are already there). Never open or reference `local-corpus/` or files outside the repository. Synthetic data only.

## Allowed paths

- `src/SmartFileSearch.Desktop/**` (main work).
- `src/SmartFileSearch.Application/**` — only for ADR §58 (public dictionary diagnostics service) and DI registration.
- New `tests/SmartFileSearch.Desktop.Tests/**`; add it to `SmartFileSearch.slnx`.
- `tests/SmartFileSearch.UnitTests/DependencyPolicyTests.cs` (or the existing architecture test) — extend for Desktop.
- `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**` — only for tests of the new Application service.
- Core, Search, DocumentProcessing, Infrastructure, Cli: no changes. If unavoidable, stop and report.

## 1. Composition (ADR §54)

- `Program`/`App`: Generic Host, `AddSmartFileSearch(new SmartFileSearchOptions())`, desktop services, view models
  (CommunityToolkit.Mvvm source generators, compiled bindings). Window appears at once with a loading state;
  initializer, settings, document list and history load off the UI thread. Dispose the host on exit. A failed
  initializer shows a localized message with "Retry", not a crash.
- MVVM: no service calls from code-behind except view-only concerns (focus, window chrome). No `async void` except UI
  event handlers. A test seam must allow composing the app with a temp data directory.

## 2. Look (ADR §55, §57; mockup decisions 1–2, 8)

Reference: Telegram for macOS / native macOS. Glass only on navigation (sidebar, toolbar); content on a solid surface;
one accent; hairline separators instead of cards; UI text 13 px, document text 15 px; Inter.

Colour tokens (implement as theme resources with these names; Light / Dark):

| Token | Light | Dark | Use |
|---|---|---|---|
| Desk | `#E3E3E8` | `#141416` | window background behind panels |
| Side | `#CCF6F6F8` | `#B82C2C30` | sidebar when OS transparency is active |
| SideSolid | `#F6F6F8` | `#2C2C30` | sidebar fallback (no transparency) |
| Bar | `#B8F8F8FA` | `#992C2C30` | toolbar surface |
| Content | `#FFFFFF` | `#1C1C1E` | content surface |
| GroupedBg | `#F2F2F7` | `#141416` | settings page background |
| Edge | `#12000000` | `#14FFFFFF` | panel edges |
| Hair | `#14000000` | `#17FFFFFF` | separators |
| Field | `#0D000000` | `#12FFFFFF` | search/filter field |
| Seg / Thumb | `#0F000000` / `#FFFFFF` | `#14FFFFFF` / `#636366` | segmented control |
| SelSide | `#0E000000` | `#14FFFFFF` | sidebar hover |
| Ink | `#1D1D1F` | `#F2F2F7` | primary text |
| Ink2 | `#2C2C2E` | `#D8D8DE` | document text |
| Muted | `#6E6E73` | `#98989F` | secondary text |
| Accent | `#0071E3` | `#0A84FF` | accent, selected sidebar row (white text) |
| Ring | `#470071E3` | `#730A84FF` | focus ring |
| Mark / MarkInk | `#FFEF9C` / `#1D1D1F` | `#4DFFD60A` / `#FFFFFF` | highlight (used from T17) |
| Ok | `#28A745` | `#30D158` | ready state |
| Warn | `#9A5B00` | `#FFD60A` | warnings (sidebar "file changed", dictionary warnings) |
| Danger | `#D70015` | `#FF453A` | destructive actions |
| Switch | `#34C759` | `#30D158` | switch on |

Format avatars (36 px circle, white bold glyph): PDF `#E5484D` "PDF", DOCX `#3E63DD` "W", MD `#7C66DC` "M↓",
TXT `#8E8E93` "TXT". Selected sidebar row: Accent fill, radius 11, white text, avatar with a 2 px white 55% ring.

If the contrast test (§5) shows a token pair below 4.5:1 for text (e.g. Muted on Side, Warn on Side), adjust that
token minimally and list the change in the report.

## 3. Screens (ADR §59)

- **Sidebar** (~280 px): header "Library" + "+" button (in T15 navigates to Start; file opening is T16); filter field
  (filters by name, case-insensitive); "Documents" list — avatar, file name (ellipsis), subtitle by state: Ready →
  pages/size + "indexed"; Stale → "File changed — reindex" (Warn); Failed → "Indexing failed" (Warn); source missing
  (`SourceExists = false`) → "Source missing — index only" (Warn); time: today → HH:mm, yesterday → "Yest.", older →
  dd.MM (localized); "Recent searches" — up to 8 from `IQueryHistory`, hidden when history is off; bottom: Settings
  button and RU/EN segmented switch.
- **Toolbar** above content: title of the current page/document; on the Document page a disabled search field
  placeholder is acceptable (search is T17).
- **Start page** (no document selected): drop zone visual, "Choose file… Ctrl+O" button (disabled or no-op until
  T16 — say which), offline note ("Works offline. Files and queries never leave this computer.").
- **Document page**: placeholder with the selected document name and state (content arrives in T16/T17).
- **Settings page**: grouped rounded lists (iOS/Telegram style), switches instead of checkboxes:
  General (Language RU/EN, Theme Light/Dark), Search (Default mode Smart/Exact, Sensitivity Low/Medium/High,
  Results 10/20/50), Synonym dictionaries (ADR §58), Data & privacy (Save query history switch; Clear history with
  confirmation; storage path note showing the real data directory; "No network is used."), Keyboard shortcuts (the
  full list from the mockup as reference text: Ctrl+O, Ctrl+F, ↓/↑, Alt+←/→, Ctrl+E, Ctrl+M, Ctrl+Shift+C,
  Ctrl+Shift+O, Ctrl+, , Esc; on macOS show ⌘). Every change saves immediately via `ISettingsStore`.
- Window: default 1280×800, minimum 960×600. Keyboard: Tab order through all controls, visible focus ring (Ring) in
  both themes, `Ctrl+,`/`⌘,` opens Settings, `Esc` leaves Settings. Icon-only buttons have tooltip and
  `AutomationProperties.Name` (VIS-11). Empty states explain themselves (VIS-12): no documents yet, filter matches
  nothing, no recent searches.

## 4. Application change (ADR §58)

Public service (e.g. `IDictionaryService.GetDictionariesAsync`) returning dictionaries (file name without directory,
built-in/user, entry count) with per-entry warnings, plus the user dictionaries directory path for "Open dictionaries
folder". Reuse the existing internal diagnostics; keep the CLI working unchanged. Opening the folder (OS launcher) is a
Desktop concern behind an interface so tests do not launch processes.

## 5. Tests (ADR §60) and verification

- `tests/SmartFileSearch.Desktop.Tests` with `Avalonia.Headless.XUnit` (check it works with xunit.v3 4.0.4; if not,
  stop and report instead of adding packages). Tests: composition with temp data dir; main window opens with sidebar
  and Start page; documents from a seeded registry appear with correct subtitles (use the public Application API to
  index small synthetic TXT/MD files); theme switch changes the variant and persists; language switch updates a
  visible string and persists; settings round-trip; history off hides recent searches; `.resx` RU/EN key parity and
  no empty values; WCAG contrast ≥ 4.5:1 for every text/background token pair used (Ink, Ink2, Muted, Warn, Accent,
  white-on-Accent against Content/Side/SideSolid/GroupedBg — compute Side over Desk), both themes.
- Dependency test: Desktop references only Application (and Core transitively); no `SmartFileSearch.Search`,
  `.DocumentProcessing`, `.Infrastructure` namespaces used in Desktop sources.
- `dotnet build SmartFileSearch.slnx -warnaserror -c Release` 0 warnings; full `dotnet test` green, per-project counts;
  Desktop.Tests total time ≤ 60 s.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Headless screenshots: save PNGs of Start, Document placeholder and Settings in Light/Dark × RU/EN to
  `artifacts/t15-screenshots/` (gitignored, not committed) and list their paths in the report — Lead checks them.
- Report: files changed, how each ADR §54–§60 item is met (file:line), glass behaviour per OS (what you could verify
  on Windows and what is untested on macOS/Linux), token adjustments, deviations, commands with exit codes.
