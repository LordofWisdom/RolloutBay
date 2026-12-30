# Versions and releases

RolloutBay follows [Semantic Versioning](https://semver.org/). The version is written once, in `Directory.Build.props`.

| Change | Example | When |
| :--- | :--- | :--- |
| Patch | 1.0.0 → 1.0.1 | Fixes and catalog corrections |
| Minor | 1.0.1 → 1.1.0 | New features; old files still open |
| Major | 1.1.0 → 2.0.0 | Settings, sets or `.rbundle.json` files of the old version need a conversion |
| `-beta` | 0.9.5-beta | Not recommended yet for computers you cannot repair yourself |

Before 1.0.0 a minor version may also contain larger changes. Only the newest version gets security fixes.

## Making a release

1. Set the version in `Directory.Build.props`, describe the changes in `CHANGELOG.md`, and check `docs/RELEASE_NOTES.md`.
2. Run `./scripts/check.ps1` and `./scripts/publish.ps1 -Release`.
3. Install the ZIP in Windows Sandbox with `Install.cmd`, install one app, remove RolloutBay again.
4. Create a signed tag: `git tag -s v1.0.0 -m "RolloutBay 1.0.0"`, then push it.
5. The *Release draft* workflow repeats the checks and attaches the ZIP and its SHA-256 to a **draft**. Read it, then publish it.

## Conditions for 1.0.0

- Program files are code-signed (decision D21).
- Findings S9, S10 and S12 in [SECURITY_FINDINGS.md](../project-management/SECURITY_FINDINGS.md) are closed.
- Installed successfully on Windows 10, on ARM64 and with a domain account.
- RolloutBay can update itself.
