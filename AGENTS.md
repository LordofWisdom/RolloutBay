# RolloutBay: guide for AI agents and new developers

RolloutBay makes a new Windows PC ready for work: a person picks a department set and it installs the apps silently.
.NET 10, WPF, Windows only. The main user is not an IT specialist, so the setup screen stays simple.

## Commands

```powershell
./scripts/check.ps1                      # build, all tests, catalog check; run before you say "done"
./scripts/check.ps1 -Filter SetEditor    # only matching tests
./scripts/verify-winget-catalog.ps1      # catalog IDs against WinGet (needs network)
dotnet run --project src/RolloutBay.Cli -- validate --json --folder .
```

`RolloutBay.Cli` is read-only: `validate`, `sets`, `plan <set-id>`, `search <text>`. Add `--json` for machine-readable
output. Exit codes: 0 success, 1 problem, 2 wrong usage. It cannot install, and that is deliberate.

## Where things are

| Path | Contents |
| :--- | :--- |
| `src/RolloutBay.Domain` | Models and rules without I/O: dependency order, phases, trust policy |
| `src/RolloutBay.Application` | Catalog, sets, icons, TR/EN texts, deployment flow. Put testable UI logic here |
| `src/RolloutBay.Infrastructure` | Windows, WinGet, files, network folders, signatures, pipe to the Worker |
| `src/RolloutBay.Desktop` | WPF screens. Tests do not reference this project; they only parse its XAML |
| `src/RolloutBay.Worker` | The only process with administrator rights; also runs the scheduled updates as `SYSTEM` |
| `src/RolloutBay.Cli` | The read-only command line |
| `scripts/install` | Installs RolloutBay itself; copied into every published folder |
| `scripts/brand/build-brand.mjs` | Makes all logo and icon files; do not edit them by hand |
| `catalog/online-office-catalog.json` | Built-in WinGet catalog. Never add an ID that you have not checked with WinGet |
| `project-management/DECISION_LOG.md` | Why things are as they are. Read it before you change a design |

## Rules

- Warnings are errors. Write the failing test first.
- Every visible text exists in Turkish and English (`LocalizationService.cs`). Colours come from theme resources.
- Never weaken a security check to make something work. The Worker treats everything it receives as hostile.
- No `UseShellExecute = true` and no `cmd /c`; pass arguments through `ArgumentList`, and check paths with `PathGuard`.
- Updates with administrator rights use only `winget --scope machine`; a user can fake entries in the normal list (D34).
- Do not promise "a single approval": some sets need more than one administrator prompt.
- Never install test software on the developer's PC. Use Windows Sandbox.
- `config/`, `logs/`, `reports/`, `installers/` and `dist/*/catalog/*.sample.json` can hold user data. Do not delete them.
- Never commit installers, passwords or real company data. Commit, push and release only when the owner asks.
- Report failed or skipped checks as they are.
