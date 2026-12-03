# SafeDriveMover

Safely relocate programs, games, and large folders off your `C:` drive onto another NTFS drive using transparent **NTFS Junctions** and **SHA-256 verification**—so shortcuts, updaters, and save data keep working without breaking.

## Download & Install

1. Download **`SafeDriveMover-Setup.exe`** from the [**Latest Release**](https://github.com/isaiah-sudo/SafeDriveMover/releases/latest).
2. Run `SafeDriveMover-Setup.exe` (Administrator privileges are requested automatically).
   - *Self-contained:* `.NET 9` is bundled inside the installer—no separate runtime download is required.
   - *Windows SmartScreen:* Because builds are not Authenticode-signed, Windows may show *"Windows protected your PC"*. Click **More info** → **Run anyway** to proceed.
3. Follow the installer wizard. Existing installations can be updated in-place (preserving all moved programs, junctions, and history), and the app can be uninstalled anytime via **Windows Settings → Apps** (uninstalling also preserves all moved data and junctions).

You can verify the download checksum against `SHA256SUMS.txt` attached to each release:

```powershell
Get-FileHash .\SafeDriveMover-Setup.exe -Algorithm SHA256
```

## Key Features

- **Drive Scanner & Safety Analyzer:** Scans `C:` for large programs, games, and folders and classifies each as **Safe**, **Caution**, or **Blocked** (protecting critical Windows system directories and services).
- **SHA-256 Integrity Verification:** Copies files to the target drive and verifies every file's SHA-256 hash before creating the NTFS Junction.
- **Transparent NTFS Junctions:** Existing paths on `C:` continue to resolve seamlessly to the new drive for shortcuts, launchers, and updaters.
- **Verify-First Mode & 1-Click Restore:** Test relocated apps before finalizing, or restore any moved item back to `C:` in one click.
- **Automatic Lock & Service Handling:** Uses Windows Restart Manager to safely close locking user apps and temporarily stops/restarts related non-critical Windows services during a move.
- **Crash Recovery & Health Checker:** Recovers incomplete transactions after unexpected interruptions and detects/repairs broken junction links.

## Requirements

- Windows 10 or Windows 11 (64-bit / `win-x64`)
- Administrator privileges (required for NTFS Junction creation and `Program Files` operations)
- A secondary **NTFS** drive with sufficient free space

## Build from Source

Requires the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows:

```powershell
# Full build, automated tests, smoke scan, and self-contained SafeDriveMover-Setup.exe
.\scripts\build.ps1

# Lightweight framework-dependent build for local development
.\scripts\build.ps1 -FrameworkDependent
```

Outputs are written to `dist\`.

## License

[MIT](LICENSE)
