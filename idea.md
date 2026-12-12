# MyNotch — Project Idea & Progress Log

> Living specification and progress tracker for **MyNotch** (our custom Windows 10/11 Dynamic Island / NotchPixel-style overlay built from scratch). Update this file after every completed task so any agent or developer can immediately pick up context.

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

## 4. Planned Modules (Roadmap)
- [x] **Step 1 — Base Notch Shell:** Borderless DComp + SkiaSharp pill, hover expand/collapse, click-through hit-testing, Per-Monitor DPI scaling.
- [x] **Step 2 — Tray Icon + WPF Settings + Persistence:** Native tray icon, lazy WPF Settings window with live preview, JSON persistence.
- [x] **Step 3 — Now Playing Media Module:** WinRT `GlobalSystemMediaTransportControlsSessionManager` for album art, track title/artist, source app/status, play/pause/next/prev buttons, and scrubbable progress bar inside expanded island + compact art/title/equalizer pill when collapsed.
- [ ] **Step 4 — Fullscreen Game/Video Auto-Hide:** Use `SHQueryUserNotificationState` (`QUNS_RUNNING_D3D_FULL_SCREEN`) / foreground fullscreen window checks to hide or slim the notch during fullscreen apps/games.
- [ ] **Step 5 — Quick Controls & Mic Indicator:** WASAPI / Core Audio (`NAudio`) for volume slider, mic mute hotkey + active-mic dot/timer.
- [ ] **Step 6 — File Shelf & Clipboard History:** Drag-and-drop temporary file tray (`IDropTarget` / `DoDragDrop`) + `AddClipboardFormatListener` history with pinning.
- [ ] **Step 7 — LAN QR File Transfer & Lazy WebView2 Drawer:** Local HTTP + QR share to phone, and lazy-initialized `WebView2` mini-drawer.

---

## 5. Task & Bugfix Changelog
- **2026-12-12 — Core Reliability Audit Fixes:**
  - Replaced margin `HTTRANSPARENT` hit testing with a rounded window region that tracks the pill geometry, including square top corners in Notch mode. The region makes outside input pass through across process boundaries; it clips the external shadow, so the renderer now uses inset edge strokes.
  - Added DPI-change handling that applies the OS suggested position and scales the surface, uses primary monitor bounds for placement, and repositions after display topology changes. Monitor selection remains primary-display based.
  - Media controls now honor SMTC capability flags for visual and input states. Serialized current-session access, discarded stale thumbnail results, avoided disposing the refresh semaphore during in-flight operations, and logged media command failures.
  - Added config normalization and atomic JSON replacement, logged malformed config, guarded native window procedures, and pinned direct NuGet versions with a generated lock file.
  - Initialized Git with a `.gitignore` for build output. Build verified successfully with zero warnings/errors using a separate output folder; live click-through, DPI, and performance still need runtime verification.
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
