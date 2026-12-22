# MyNotch

Dynamic Island & PC Deck companion for Windows 10/11 — hardware-accelerated Skia + Direct3D11/DirectComposition overlay with live Liquid Glass refraction, media & synced lyrics, gaming HUD strip, AI coding agent monitor, clipboard & file shelf, and phone companion over Wi-Fi.

## Download (v1.2.1)

- **Direct Executable:** [`MyNotch.exe`](https://github.com/Goatissues/MyNotch/releases/latest/download/MyNotch.exe) (self-contained, ReadyToRun, Obfuscar-hardened)
- **Archive Package:** [`MyNotch.zip`](https://github.com/Goatissues/MyNotch/releases/latest/download/MyNotch.zip) (`MyNotch.exe` + `MyNotch.exe.sha256`)
- **Checksum:** [`MyNotch.exe.sha256`](https://github.com/Goatissues/MyNotch/releases/latest/download/MyNotch.exe.sha256)
- **All Releases:** [GitHub Releases](https://github.com/Goatissues/MyNotch/releases)

Verify integrity in PowerShell:
```powershell
Get-FileHash .\MyNotch.exe -Algorithm SHA256
```

## Build from Source

Requires **.NET 10 SDK** on Windows 10/11 (`x64`):
```powershell
dotnet build MyNotch.csproj
```
