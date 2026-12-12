# MyNotch — Project Idea & Progress Log

> Living specification and progress tracker for **MyNotch** (our custom Windows 10/11 Dynamic Island / NotchPixel-style overlay built from scratch). **Rule: Always update this file automatically after every completed task** so any agent or developer can immediately pick up context.

---

## 1. Vision & Goal
Build a lightweight, native-feeling Windows top-edge Notch / Floating Island utility inspired by NotchPixel, with:
- Near-zero idle CPU (`0%` when not animating) and low memory footprint.
- Smooth DirectComposition-composited rounded corners, soft edge treatment, and per-pixel alpha transparency.
- Modular expandable pill architecture for live media controls, system quick controls, file shelf, clipboard history, fullscreen auto-hide, and more.

---

## 2. Tech Stack & Architecture
- **Runtime / SDK:** C# on `.NET 10` (`net10.0-windows10.0.19041.0`)
- **Overlay Window (`Windowing/NotchWindow.cs`):**
  - Raw Win32 `HWND` (`WS_POPUP`, `WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP`).
  - Fixed window sized to expanded bounds + shadow padding; pill animates inside it so the OS window never resizes during transitions.
  - A dynamic rounded window region follows the visible pill, so transparent margins fall outside the HWND hit area. The region also clips drawing, so the current edge treatment is inset rather than an external drop shadow.
  - Hover expand/collapse via `WM_MOUSEMOVE` + `TrackMouseEvent(TME_LEAVE)` + collapse grace timer.
  - Animation driven by WPF `CompositionTarget.Rendering` + `Stopwatch` `dt`-based exponential smoothing, subscribed **only** while animating (`0%` idle CPU).
  - Per-Monitor V2 DPI awareness via `app.manifest` and `WM_DPICHANGED`.
- **DirectComposition & 2D Renderer (`Rendering/NotchRenderer.cs`):**
  - `Direct3D 11` + `DXGI` premultiplied-alpha flip-model swap chain (`CreateSwapChainForComposition`) bound to `HWND` via `DirectComposition`.
  - `SkiaSharp` CPU-rasterizes into a cached premultiplied BGRA bitmap with reused `SKTypeface` / `SKFont` / `SKPaint` / `SKPath` objects; the bitmap is copied to the D3D11 swap chain for DirectComposition.
  - Three inset edge strokes preserve pill depth inside the input region. An external drop shadow needs a separate visual surface if it must remain click-through.
  - Uses `Present(0, PresentFlags.None)` because `CompositionTarget.Rendering` already paces frames to DWM VSync.
- **System Tray (`Windowing/TrayIcon.cs`):**
  - Native Win32 `Shell_NotifyIcon` with a SkiaSharp-generated `HICON` and native popup menu (`Settings...`, `Toggle Notch / Island Mode`, `Exit`).
- **Settings UI (`UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`):**
  - Lazy-instantiated WPF window (created only when opened, disposed when closed).
  - Live preview of Mode (`Notch` / `Island`), Top Gap, Horizontal/Vertical Offsets, Collapsed & Expanded Dimensions/Radii, ARGB Hex Colors + Theme Presets (`Obsidian`, `Midnight`, `Emerald`, `Rose`), Animation Smoothing & Collapse Delay, plus `Pin Expanded Preview`.
- **Persistence (`Services/ConfigStore.cs`, `Models/NotchConfig.cs`):**
  - Serializes `NotchConfig` as JSON to `%AppData%\MyNotch\config.json`.

---

## 3. Workspace File Map
| File | Purpose |
|---|---|
| `MyNotch.csproj` | `.NET 10` WPF project + `SkiaSharp`, `Vortice.Direct3D11`, `Vortice.DirectComposition`, `Vortice.DXGI` |
| `app.manifest` | `PerMonitorV2` DPI awareness |
| `App.xaml` / `App.xaml.cs` | App lifecycle (`OnExplicitShutdown`), coordinates `NotchWindow`, `TrayIcon`, `SettingsWindow`, and dispatcher exception guard |
| `Models/NotchConfig.cs` | Notch/Island parameters, offsets, colors, motion settings |
| `Models/MediaState.cs` | Immutable Now Playing snapshot (title, artist, album art, timeline, capabilities) |
| `Services/ConfigStore.cs` | JSON load/save in `%AppData%\MyNotch\config.json` |
| `Services/MediaService.cs` | WinRT SMTC listener for track metadata, thumbnail decoding, and media transport actions |
| `Rendering/NotchRenderer.cs` | CPU SkiaSharp renderer feeding a D3D11 + DirectComposition surface (collapsed pill + expanded Now Playing UI) |
| `Windowing/NotchWindow.cs` | Win32 topmost click-through notch `HWND` & `dt`-based animation state machine |
| `Windowing/TrayIcon.cs` | Native Win32 tray icon & popup menu |
| `UI/SettingsWindow.xaml` / `.cs` | Lazy WPF settings & live preview editor |
| `idea.md` | This project specification and progress log |

---

## 4. Planned Modules & Feature Backlog (Analyzed from notchpixel.com)

### Completed Foundation
- [x] **Base Notch Shell:** Borderless DComp + SkiaSharp pill, hover expand/collapse, dynamic window region click-through, Per-Monitor DPI scaling.
- [x] **Tray Icon + WPF Settings + Persistence:** Native tray icon, lazy WPF Settings window with live preview, atomic JSON persistence.
- [x] **Now Playing Media Controls (v1):** WinRT SMTC (`GlobalSystemMediaTransportControlsSessionManager`) album art, title/artist, source badge, play/pause/next/prev, scrubbable progress bar, compact pill art + equalizer.

### Visual & UX Polish (NotchPixel Aesthetic Reference)
- **True MacBook Notch Concave Fillets:** Inverted upper outer corner fillets (`Notch` mode) so top edges curve smoothly into the screen bezel instead of sharp 90° corners.
- **Top Tab Navigation Bar in Expanded Island:** Horizontal icon tab bar at the top of the expanded card (`Music`, `Notifications`, `Quick Controls`, `Shelf`, `Clipboard`, `Widgets`, `Launcher`, `Calls`, `Web`, `AI Agents`, `Settings` + quick `Palette` switcher).
- **Surface & Theme Presets:** `Liquid Glass` (backdrop blur / refraction look + specular hairline border), `Acrylic`, `Pure Black` (OLED bezel blend), `Graphite`, `Pure White` (light mode), plus soft themes (`Rosé`, `Lavender`, `Peach`, `Sakura`, `Candy Glass`).
- **Music Polish:** Album-art ambient card background tint, live 30fps resting visualizer (pixel dot grid / rounded bars), 5 progress bar styles (standard, wavy, themed), per-app music rules (exclude browsers/games), and optional synced lyrics drawer (`LRCLIB`).
- **Resting Pill Faces & Motion:** Configurable resting faces when no music is playing (Clock, Date, Weather, Battery, CPU/Temp, Next Event, Hidden-until-hover) + `Open delay`, `Fluid / Balanced / Battery saver` motion presets, and left/center/right side placement + multi-monitor selector.

### Selectable Feature Modules (Pick One-by-One)
1. **Fullscreen Game/Video Auto-Hide & Slim Game Strip** (`SHQueryUserNotificationState` + foreground fullscreen detection; hide in fullscreen or switch to slim telemetry strip `FPS / CPU / GPU / RAM / Net`).
2. **Global Hotkeys (`Settings > Keys`)** (`RegisterHotKey` for Toggle Island `Ctrl+Alt+N`, Play/Pause `Ctrl+Alt+P`, Global Mic Mute `Ctrl+Alt+M`, Hide `Ctrl+Alt+H`, Screenshot `Ctrl+Alt+S`, Color Picker `Ctrl+Alt+C`).
3. **Quick Controls Tab & Status Pop-ups** (Vertical Volume & DDC Monitor Brightness pill sliders, output/input device switcher, Wi-Fi / Bluetooth / Night Light / Focus / Mute toggles, Windows power plans, plus top-center HUD pop-ups for Volume, Brightness, Caps/Num/Scroll Lock, and Battery/Bluetooth).
4. **Calls, Global Mic Mute & Privacy Sensor Dot** (Core Audio `IAudioEndpointVolume` + `IAudioSessionManager2` event-driven mic/camera/screen-in-use dot naming active app, global mute hotkey, call timer, and muted-mic alert).
5. **Notifications Mirror & Reminders** (WinRT `UserNotificationListener` stacked alerts with app icons + slide-down Reminder banners with Snooze/Done).
6. **File Shelf & LAN QR Phone Transfer** (`IDropTarget` / `DoDragDrop` multi-file shelf with format badges + local HTTP server + QR code to send/receive files & clipboard over Wi-Fi).
7. **Clipboard History + Snippets + OCR** (`AddClipboardFormatListener` capturing text, links, images, files, pinned snippets, DPAPI encryption, password-manager exclusion, and Windows OCR "Copy text" on images).
8. **Widgets Grid (2×2 Cards & Desktop Pinning)** (Clock/Day Clock, Weather, Focus Timer, Countdown, To-do, Quick Note, Batteries, PC Stats, Ping, Calculator, Calendar strip).
9. **Launcher & Capture Tools** (Screenshot, Snip, Screen+Audio Recording with red `REC` pill, 6 customizable app shortcut slots, Color Picker).
10. **Lazy WebView2 Drawer** (Pinned sites like YouTube/YT Music/Spotify/Wikipedia, initialized only when opened so 0 MB at idle).
11. **AI Agents Monitor (`>_` Tab)** (Status cards for Claude Code, Codex, Antigravity, custom agents: `needs you`, `working`, `done`, elapsed time, workspace).
12. **Loopback HTTP / CLI Automation API** (Local `127.0.0.1` `/notify` and `/tile` endpoints for pushing custom alerts/tiles from scripts).
13. **Stream Chat & OBS Pill / Desktop Extras** (Twitch/YouTube chat drawer, OBS `REC` scene pill, Custom 3D Alt+Tab, Live Video Wallpaper, Custom Taskbar/Dock).

---

## 5. Task & Bugfix Changelog
- **2026-12-12 — Analyzed `notchpixel.com` Reference Design & Full Feature Blueprint:**
  - Inspected `notchpixel.com` (homepage, 18 Tour tabs, `/footprint`, `/updates`, `/press`, `/features/*`, `/guides/`) via browser analysis and online search.
  - Documented NotchPixel's visual anatomy (concave upper notch fillets, Liquid Glass/Acrylic/Pure Black/Soft themes, top icon tab bar, resting faces, 30fps equalizer dot/bar styles, album-art ambient tint, ClearType crispness, and ~13 MB / 0% idle CPU target) and full 13-module roadmap in Section 4.
  - Added explicit rule to automatically update `idea.md` after every task.
- **2026-12-12 — Core Reliability Audit Fixes:**
- **2026-12-12 — Core Reliability Audit Fixes:**
  - Replaced margin `HTTRANSPARENT` hit testing with a rounded window region that tracks the pill geometry, including square top corners in Notch mode. The region makes outside input pass through across process boundaries; it clips the external shadow, so the renderer now uses inset edge strokes.
  - Added DPI-change handling that applies the OS suggested position and scales the surface, uses primary monitor bounds for placement, and repositions after display topology changes. Monitor selection remains primary-display based.
  - Media controls now honor SMTC capability flags for visual and input states. Serialized current-session access, discarded stale thumbnail results, avoided disposing the refresh semaphore during in-flight operations, and logged media command failures.
  - Added config normalization and atomic JSON replacement, logged malformed config, guarded native window procedures, and pinned direct NuGet versions with a generated lock file.
  - Initialized Git with a `.gitignore` for build output. Build verified successfully with zero warnings/errors; app startup, live click-through, DPI, and performance still need runtime verification.
- **2026-12-12 — Fixed Build Lock and Window Region Startup Crash:**
  - The first `dotnet run` attempt could not replace `MyNotch.exe` because the existing app process still held it open. After closing that instance, startup exposed an incorrect P/Invoke library for `CreateRectRgn`; changed the import from `user32.dll` to `gdi32.dll`.
  - Rebuilt and launched successfully from the workspace output. The app process remains running; interactive click-through and DPI behavior still need verification.
- **2026-12-12 — Initial Scaffold & Settings UI:**
  - Installed `.NET SDK 10.0.405` via `winget`.
  - Created base `MyNotch` project, D3D11/DirectComposition/SkiaSharp renderer, Win32 click-through `NotchWindow`, `TrayIcon`, `ConfigStore`, and WPF `SettingsWindow`.
- **2026-12-12 — Fixed Right-Click Crash, Eliminated Lag, Added `idea.md`:**
  - **Root cause of right-click crash:** During `SettingsWindow.InitializeComponent()`, setting `Minimum` on XAML `Slider` controls coerced `Value` and fired `SliderValueChanged` -> `PushLiveConfig()` while `_isLoadingUi` was still `false` and `_workingConfig` / later controls were not yet ready (`NullReferenceException` inside `WndProc`, terminating `MyNotch.exe`). Fixed by setting `_isLoadingUi = true` before `InitializeComponent()`, guarding `PushLiveConfig()` with `if (_isLoadingUi || !IsLoaded) return;`, marshaling `OpenSettings` / `ToggleMode` / `ExitApp` via `Dispatcher.BeginInvoke`, and adding `DispatcherUnhandledException` handling in `App.xaml.cs`.
  - **Root cause of lag:** `NotchRenderer` was running an expensive CPU Gaussian blur (`SKImageFilter.CreateDropShadow(0, 4, 10, 10, ...)`) and allocating `SKPaint`/`SKFont`/`SKTypeface`/`SKPath` on every frame, combined with low-resolution `WM_TIMER` (`16ms`) + blocking `_swapChain.Present(1, ...)`. Replaced with a fast 3-layer vector soft shadow + cached Skia objects + `Present(0, PresentFlags.None)`, and moved animation to DWM-synced `CompositionTarget.Rendering` with `Stopwatch` `dt`-based smoothing (still detaches when idle for `0%` CPU).
- **2026-12-12 — Added Now Playing Media Controls:**
  - Added `Models/MediaState.cs` and `Services/MediaService.cs` using WinRT `GlobalSystemMediaTransportControlsSessionManager` (event-driven session/media/playback/timeline listeners + `128x128` downscaled `SKImage` album art caching).
  - Updated `Rendering/NotchRenderer.cs` with compact collapsed Now Playing view (mini art, truncated title, equalizer bars) and expanded Now Playing UI (rounded album art, title/artist/source badge, elapsed/duration timestamps, scrubbable progress bar, Previous/Play-Pause/Next buttons with hover/press states).
  - Updated `Windowing/NotchWindow.cs` and `App.xaml.cs` with click/scrub hit-testing (`WM_LBUTTONDOWN` / `WM_LBUTTONUP` / `SetCapture`) and an on-demand `250ms` progress timer that runs only while expanded and playing (`0%` idle CPU otherwise).
