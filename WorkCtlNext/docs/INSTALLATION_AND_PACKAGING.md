# WorkCtl Installation, Packaging, and Settings

## 1. Prerequisites
- **Operating System**: Windows 10/11 (x64)
- **Runtime**: .NET 10 Windows Desktop Runtime (`net10.0-windows`)
- **Recommended Shell**: PowerShell 7 (`pwsh.exe`), with Windows PowerShell 5.1 (`powershell.exe`) and `cmd.exe` also supported

## 2. Install via Scoop (Recommended)
WorkCtl is published as `workctl-next` in the `voidwalker-at` Scoop bucket so it coexists cleanly with any legacy `workctl.cmd` installation:

```powershell
scoop bucket add voidwalker-at https://github.com/Voidwalker-AT/scoop-bucket
scoop install voidwalker-at/workctl-next
```

### Exposed Commands
- `workctl-terminal` — Launches the standalone native ConPTY WPF terminal application.
- `wctl` — Launches the structured read-only CLI (`wctl --version`, `wctl --help`, `wctl context --json`, etc.).
- `workctl-next` — Alias to the CLI executable.

### Upgrade & Uninstall
```powershell
scoop update workctl-next
scoop uninstall workctl-next
```

## 3. Portable ZIP Installation
1. Download `WorkCtl-v<version>-windows-x64-portable.zip` and `SHA256SUMS.txt` from GitHub Releases.
2. Verify the archive checksum:
   ```powershell
   Get-FileHash .\WorkCtl-v<version>-windows-x64-portable.zip -Algorithm SHA256
   ```
3. Extract to a user-owned folder (for example, `C:\Tools\WorkCtl`) and run `workctl-terminal.exe` or `wctl.cmd`.

## 4. Settings Authority & Persistence
- **Default Settings File**: `%LOCALAPPDATA%\WorkCtl\settings.json`
- **Override Environment Variable**: `WORKCTL_SETTINGS_PATH` (useful for isolated testing, CI, or portable profiles without touching user settings)
- Scoop upgrades and uninstalls do not delete `%LOCALAPPDATA%\WorkCtl\settings.json`.

## 5. Reproducible Local Packaging from Source
```powershell
python WorkCtlNext\packaging\build_portable_release.py --version 1.0.0-rc.2 --output-dir dist
```

This script builds the Release solution (`0` warnings, `0` errors), stages `workctl-terminal.exe`, `workctl-next.exe`, `wctl.cmd`, and `WorkCtl.Predictor.dll`, and writes:
- `WorkCtl-v<version>-windows-x64-portable.zip`
- `SHA256SUMS.txt`
- `package_manifest.json`
