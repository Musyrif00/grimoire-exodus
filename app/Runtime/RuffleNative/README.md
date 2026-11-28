# Native Ruffle runtime

This directory is populated by `exodus.ps1` (`Get-NativeRuffleRuntime`) with the
pinned prebuilt grimcodex native engine used by the separate
`Grimoire Exodus Ruffle.exe` build variant. The staged files are build artifacts
and are intentionally not committed:

- `grimcodex-engine.exe`, extracted from the `v1.1.0` release asset
  `grimcodex-engine.zip`.
- `LICENSE` (GPL-3.0) and `LICENSE-RUFFLE.md` (upstream Ruffle notices), fetched
  at the pinned source commit.
- `SOURCE.txt`, a generated pointer to the corresponding source.

The script verifies the archive SHA-256, requires the archive to contain exactly
one entry, and verifies the extracted executable SHA-256, its x64 PE machine
type, and each license hash before staging. The default Flash build does not use
this directory. See `docs/native-ruffle-build-plan.md` for the pins.
