## 13. OpenCode V2 Project Configuration — 2026-12-17
- Added project-level OpenCode watcher exclusions and concise project, UI design, and verification guidance.

# MyNotch — Project Idea & Progress Log

> Living specification and progress tracker for **MyNotch** (our custom Windows 10/11 Dynamic Island / NotchPixel-style overlay built from scratch). **Rule: Always update this file automatically after every completed task** so any agent or developer can immediately pick up context.

## 0. Current Build Selection — 2026-12-14

* The active `MyNotch.csproj` builds the root WPF + Win32 + DirectComposition + SkiaSharp application (`App.xaml.cs`, `Models/`, `Rendering/`, `Services/`, `UI/`, `Windowing/`), excluding `MyNotchWindows/`.

* Default dimensions match the user's exact specification (`168×33 px` collapsed, `380×152 px` expanded, `0,0` offsets, `12 px` concave bezel ears + Apple continuous squircle corners), fully alterable via Settings → Dimensions and `Size` / `Open size` sliders.

* Complete 10-module NotchPixel feature suite integrated natively into the zero-idle-CPU DirectComposition shell: **Music** (with inline footer volume slider, 5 progress styles, horizontal album-streak wash, synced lyrics), **Web Drawer**, **Notifications & Reminders** (OTP auto-copy, app icons, banners), **AI Agents** (local process detection + `127.0.0.1:47823` loopback API), **File Shelf & LAN QR Phone Transfer** (`WM_DROPFILES` + dependency-free QR code + Wi-Fi HTTP swap server), **Clipboard History** (`AddClipboardFormatListener`, DPAPI encrypted, password-manager exclusion, pins), **Widgets & Focus Timer** (2×2 grid with Clock/World Clock, To-do, Weather, Focus countdown + resting pill), **Quick Controls** (vertical sliders, 3×2 badges, power modes), **Launcher & Capture** (Screenshot, Snip, Record `REC` pill, Eyedropper Color Picker, 6 customizable app slots), and **Calls & Global Mic Mute** (`Ctrl+Alt+M` + privacy sensor dot), plus the **Floating Liquid Glass Taskbar** (`TaskbarWindow.cs`).

## 1. Vision & Goal

Build a lightweight, native-feeling Windows top-edge Notch / Floating Island utility inspired by NotchPixel, with:

* Near-zero idle CPU (`0%` when not animating) and low memory footprint.

* Smooth DirectComposition-composited rounded corners, soft edge treatment, and per-pixel alpha transparency.

* Modular expandable pill architecture for live media controls, system quick controls, file shelf, clipboard history, fullscreen auto-hide, and more.

## 2. Tech Stack & Architecture

* **Runtime / SDK:** C# on `.NET 10` (`net10.0-windows10.0.19041.0`)

* **Overlay Window (`Windowing/NotchWindow.cs`):**

  * Raw Win32 `HWND` (`WS_POPUP`, `WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP`).

  * Fixed window sized to expanded bounds + shadow padding; pill animates inside it so the OS window never resizes during transitions.

  * A dynamic rounded window region follows the visible pill, so transparent margins fall outside the HWND hit area. The region also clips drawing, so the current edge treatment is inset rather than an external drop shadow.

  * Hover expand/collapse via `WM_MOUSEMOVE` + `TrackMouseEvent(TME_LEAVE)` + collapse grace timer.

  * Animation driven by WPF `CompositionTarget.Rendering` + `Stopwatch` `dt`-based exponential smoothing, subscribed **only** while animating (`0%` idle CPU).

  * Per-Monitor V2 DPI awareness via `app.manifest` and `WM_DPICHANGED`.

* **Windows.UI.Composition & 2D Renderer (`Rendering/CompositionGlassHost.cs`, `Rendering/NotchRenderer.cs`):**

  * 3-layer GPU compositor visual tree (`DesktopWindowTarget` with `DwmExtendFrameIntoClientArea(-1)` and `DWMWA_USE_HOSTBACKDROPBRUSH`) hosted on the Win32 `HWND`:

    1. `_glassVisual`: Live untinted `HostBackdropBrush` -> `GaussianBlurEffect` -> `SaturationEffect`, masked pixel-for-pixel via `CompositionMaskBrush` to SkiaSharp's `_pillPath`; Skia applies one unified tint over the pane and rim.

    2. `_rimVisual`: Low-blur, high-saturation `HostBackdropBrush` optical bevel, masked to a feathered inner perimeter ring at reduced opacity.

    3. `_uiVisual`: `Direct3D 11` + `DXGI` premultiplied-alpha flip-model swap chain (`CreateSwapChainForComposition`) rasterized by `SkiaSharp` for tabs, album art, visualizers, wavy progress bar, and specular rim.

  * Pure-C# `[GeneratedComInterface]` `IGraphicsEffectD2D1Interop` (`StrategyBasedComWrappers`) effect graphs require zero `Win2D.uwp` / UWP CRT dependencies and work natively in screenshots and recordings (`WDA_NONE` by default unless `AlwaysHiddenFromCaptures` is selected).

  * Uses `Present(0, PresentFlags.None)` because `CompositionTarget.Rendering` already paces frames to DWM VSync.

* **System Tray (`Windowing/TrayIcon.cs`):**

  * Native Win32 `Shell_NotifyIcon` with a SkiaSharp-generated `HICON` and native popup menu (`Settings...`, `Toggle Notch / Island Mode`, `Exit`).

* **Settings UI (`UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`):**

  * Lazy-instantiated WPF window (created only when opened, disposed when closed).

  * Live preview of Mode (`Notch` / `Island`), Top Gap, Horizontal/Vertical Offsets, Collapsed & Expanded Dimensions/Radii, ARGB Hex Colors + Theme Presets (`Obsidian`, `Midnight`, `Emerald`, `Rose`), Animation Smoothing & Collapse Delay, plus `Pin Expanded Preview`.

* **Persistence (`Services/ConfigStore.cs`, `Models/NotchConfig.cs`):**

  * Serializes `NotchConfig` as JSON to `%AppData%\MyNotch\config.json`.

## 3. Workspace File Map

| File | Purpose | 
| ----- | ----- | 
| `MyNotch.csproj` | Active `.NET 10` WinForms build of the Windows-only `OpenPixelPort/` source | 
| `MyNotch.Wpf.csproj.disabled` | Preserved project settings for the original WPF MyNotch implementation | 
| `MyNotchWindows/` | Adapted Windows source, assets, license, and attribution notice | 
| `app.manifest` | `PerMonitorV2` DPI awareness | 
| `App.xaml` / `App.xaml.cs` | App lifecycle (`OnExplicitShutdown`), coordinates `NotchWindow`, `TrayIcon`, `SettingsWindow`, and dispatcher exception guard | 
| `Models/NotchConfig.cs` | Notch/Island parameters, monitor/placement, resting face, music rules, colors, motion | 
| `Models/NotchTheme.cs` | Built-in theme presets (`LiquidGlass`, `PureBlack`, `Obsidian`, `Acrylic`, `Graphite`, `Rose`, `Lavender`, `Peach`, `Sakura`, `PureWhite`) | 
| `Models/MediaState.cs` | Immutable Now Playing snapshot (title, artist, album art, ambient color, timeline, capabilities) | 
| `Models/NotchFeatureModels.cs` | Models & snapshots for Quick Controls, HUD pop-ups, Notifications Mirror, and Reminders | 
| `Models/SystemStatus.cs` | Lightweight CPU %, battery %, charging, and clock snapshot | 
| `Services/CoreAudioService.cs` | Core Audio COM master volume/mute, output endpoint switcher, and hardware volume callbacks | 
| `Services/QuickControlsService.cs` | Volume, DXVA2 monitor brightness, WinRT Wi-Fi/Bluetooth radios, Power Plan cycling, DND, and Volume/Lock/Power HUD pop-ups | 
| `Services/NotificationReminderService.cs` | Windows `UserNotificationListener` toast mirror + persistent JSON Reminders (`%AppData%\MyNotch\reminders.json`) + banners | 
| `Services/ConfigStore.cs` | JSON load/save in `%AppData%\MyNotch\config.json` | 
| `Services/MediaService.cs` | WinRT SMTC listener, ambient color extraction, app rules, thumbnail decoding, transport actions | 
| `Services/MonitorService.cs` | Multi-monitor enumeration (`EnumDisplayMonitors`) and target monitor bounds resolution | 
| `Services/FullscreenMonitorService.cs` | Detects D3D/borderless fullscreen apps on target monitor (`SHQueryUserNotificationState` + foreground rect) | 
| `Services/GlobalHotkeyService.cs` | Registers system-wide Win32 hotkeys (`RegisterHotKey`) for Toggle, Hide, and Play/Pause | 
| `Services/StartupService.cs` | Manages Windows startup registration in `HKCU\...\Run` | 
| `Services/SystemStatusService.cs` | On-demand `GetSystemTimes` CPU %, `GlobalMemoryStatusEx` RAM %, battery, network throughput, and clock | 
| `Services/LocalWeatherService.cs` | Opt-in Windows geolocation, coarse reverse-geocoded area, and current weather while Status is active | 
| `Services/LyricsService.cs` | On-demand LRCLIB time-synced LRC lyrics fetcher and binary-search line matcher | 
| `Rendering/CompositionGlassHost.cs` | 3-layer `Windows.UI.Composition` `HostBackdropBrush` + edge-bevel GPU glass host with pure-C# `IGraphicsEffectD2D1Interop` | 
| `Rendering/NotchRenderer.cs` | CPU SkiaSharp UI/rim renderer feeding D3D11 swap chain + `CompositionGlassHost` masks | 
| `Windowing/NotchWindow.cs` | Win32 topmost click-through notch `HWND` & `dt`-based animation state machine | 
| `Windowing/TrayIcon.cs` | Native Win32 tray icon & popup menu | 
| `UI/SettingsWindow.xaml` / `.cs` | Lazy WPF settings & live preview editor | 
| `idea.md` | This project specification and progress log | 

## 4. Planned Modules & Feature Backlog (Analyzed from notchpixel.com)

### Completed Foundation

* $$
  x
  $$

  **Base Notch Shell:** Borderless DComp + SkiaSharp pill, hover expand/collapse, dynamic window region click-through, Per-Monitor DPI scaling.

* $$
  x
  $$

  **Tray Icon + WPF Settings + Persistence:** Native tray icon, lazy WPF Settings window with live preview, atomic JSON persistence.

* $$
  x
  $$

  **Now Playing Media Controls (v1):** WinRT SMTC (`GlobalSystemMediaTransportControlsSessionManager`) album art, title/artist, source badge, play/pause/next/prev, scrubbable progress bar, compact pill art + equalizer.

* $$
  x
  $$

  **Notch Visual Polish Pass (#1):**

  * Concave MacBook-style upper outer corner fillets (`Notch` mode) with exact concave GDI region ears (`CreateEllipticRgn` + `RGN_DIFF`) so corners stay smooth and click-through.

  * Top icon tab bar inside expanded card (`Music`, `Status`, plus `Lyrics`, `Palette` theme switcher, and `Settings` gear buttons).

  * 10 built-in theme presets (`Liquid Glass` sheen, `Pure Black`, `Obsidian`, `Acrylic`, `Graphite`, `Rosé`, `Lavender`, `Peach`, `Sakura`, `Pure White`).

  * Music polish: ambient album-art card glow, animated 30fps resting visualizers (`RoundedBars`, `PixelDots`, `Off`), `Wavy` / `Standard` / `Glow` progress bar styles, per-app music filter rules (`All`, `Exclude`, `Only Listed`), and on-demand LRCLIB synced lyrics view.

* $$
  x
  $$

  **Resting Pill Faces & Placement Controls (#2):**

  * Resting pill faces when no music is playing (`ClockDate`, `Clock`, `Battery`, `Cpu`, `Brand`, `MinimalDot`) plus `HiddenUntilHover` whisper-handle mode.

  * Configurable `OpenDelayMs` + `CollapseDelayMs`, `Left`/`Center`/`Right` placement, and multi-monitor selector (`MonitorService`).

* $$
  x
  $$

  **Fullscreen Top-Edge Handle, Auto-Pill, Auto-Hide & Slim Game Strip (#3):** `FullscreenMonitorService` (`SHQueryUserNotificationState` + front-to-back Z-order fullscreen & maximized window detection on target monitor covering D3D games, Chrome/Brave/Edge/Firefox F11, fullscreen videos, and maximized apps, with excluded apps list) with `TopEdgeHandle` (default: shrinks into a sleek `92×5px` hover-to-open top-edge handle), `FloatingPill`, `ShowNormal`, `Hide`, and `GameStrip` (`Glass` / `NumbersOnly`, CPU %, RAM %, usage bars, network speed, clock).

* $$
  x
  $$

  **Capture Visibility, General & Global Hotkeys (#4):** `CaptureVisibilityMode` (`Auto` / `AlwaysVisibleInCaptures` / `AlwaysHiddenFromCaptures`), `LaunchOnStartup` registry toggle, `DefaultTabMode`, `ReverseMouseWheel` tab switching, tray `Hide / Show Island`, and `GlobalHotkeyService` (`Ctrl+Alt+N`, `Ctrl+Alt+H`, `Ctrl+Alt+P`).

* $$
  x
  $$

  **Quick Controls Tab & Status HUD Pop-ups (#5):** `CoreAudioService` + `QuickControlsService` matching NotchPixel's exact layout (2 bottom-up vertical pill sliders for Brightness & Volume, 3×2 grid with Wi-Fi / Bluetooth / Night light / Focus / Mute / Battery colored circle badges, and full-width `Battery | Balanced | Performance` segmented pill bar) plus transient Volume/Brightness/Caps/Num/Scroll Lock/Power HUD pop-ups.

* $$
  x
  $$

  **Notifications Mirror & Reminders (#7):** `NotificationReminderService` (`UserNotificationListener` live toast mirroring + Shell `AppsFolder` / process EXE real app-icon extraction into `SKImage` so WhatsApp/browsers/Desktop apps show crisp icons) with NotchPixel's exact 3-card stacked layout, top-right white unread dot, relative timestamps (`now`/`2m`), mouse-wheel list scrolling (`1-3 of N, scroll for more`), `Clear all`, slide-down alert banners, and persistent JSON Reminders.

### Remaining Feature Modules (Pick One-by-One)

 4. **Calls, Global Mic Mute & Privacy Sensor Dot** (Core Audio `IAudioEndpointVolume` + `IAudioSessionManager2` event-driven mic/camera/screen-in-use dot naming active app, global mute hotkey, call timer, and muted-mic alert).

 5. **File Shelf & LAN QR Phone Transfer** (`IDropTarget` / `DoDragDrop` multi-file shelf with format badges + local HTTP server + QR code to send/receive files & clipboard over Wi-Fi).

 6. **Clipboard History + Snippets + OCR** (`AddClipboardFormatListener` capturing text, links, images, files, pinned snippets, DPAPI encryption, password-manager exclusion, and Windows OCR "Copy text" on images).

 7. **Widgets Grid (2×2 Cards & Desktop Pinning)** (Clock/Day Clock, Weather, Focus Timer, Countdown, To-do, Quick Note, Batteries, PC Stats, Ping, Calculator, Calendar strip).

 8. **Launcher & Capture Tools** (Screenshot, Snip, Screen+Audio Recording with red `REC` pill, 6 customizable app shortcut slots, Color Picker).

 9. **Lazy WebView2 Drawer** (Pinned sites like YouTube/YT Music/Spotify/Wikipedia, initialized only when opened so 0 MB at idle).

10. **AI Agents Monitor (`>_` Tab)** (Status cards for Claude Code, Codex, Antigravity, custom agents: `needs you`, `working`, `done`, elapsed time, workspace).

11. **Loopback HTTP / CLI Automation API** (Local `127.0.0.1` `/notify` and `/tile` endpoints for pushing custom alerts/tiles from scripts).

12. **Stream Chat & OBS Pill / Desktop Extras** (Twitch/YouTube chat drawer, OBS `REC` scene pill, Custom 3D Alt+Tab, Live Video Wallpaper, Custom Taskbar/Dock).

## 5. Task & Bugfix Changelog

* **2026-12-14 — Settings Window Obsidian & Pixel-N Polish (`SettingsWindow.xaml(.cs)`):**

  * Added the Pixel-N sidebar header badge (`MyNotch` + `v10`), updated dark obsidian tokens (`#EFEDE8` / `#0C0C0E` segmented active & primary CTA buttons, neutral dark ComboBox item highlights), and aligned `MiniPreviewShell` (`Lightfall` / `NotchPixel`, Pixel-N emblem, 4 nav dots).

* **2026-12-14 — NotchPixel Add-Site Modal, Brand Web Icons & Flush Top-Edge Handle (`WebDrawerService`, `NotchRenderer(.Modules)`, `NotchWindow`, `App`):**

  * Replaced the plain WPF popup in `Services/WebDrawerService.cs` (`PromptAddSite`) with a frameless dark NotchPixel dialog (`WindowStyle.None`, rounded `#101116` container, draggable header bar, quick-pick presets `Claude`/`ChatGPT`/`GitHub`/`Perplexity`/`Notion`/`Reddit`, rounded dark inputs, tint selector, and crisp unclipped pill buttons).

  * Added real brand vector icons in `Rendering/NotchRenderer.Modules.cs` (`DrawWebSiteBadge`: YouTube Music ring+triangle, YouTube play emblem, Spotify 3-arc circle, Wikipedia `W`) plus live async cached favicon loading in `Services/WebDrawerService.cs` (`%LocalAppData%\MyNotch\favicons\`, wired via `UpdateWebIcons`).

  * Upgraded `DrawHiddenHandle` (`Rendering/NotchRenderer.cs`), `UpdateInputRegion` (`Windowing/NotchWindow.cs`), specular rim gradient continuity on concave ears, and Pixel-N `RestingFace.Brand` mark so the top-edge strip sits flush with the top bezel edge like NotchPixel.

* **2026-12-14 — Per-Tab Clean-Room NotchPixel Anatomy, Lucide Vectors & Corner-Safe Paddings (`NotchConfig`, `NotchWindow`, `NotchRenderer`, `NotchRenderer.Modules`):**

  * Added smooth per-tab spring expansion sizing in `Windowing/NotchWindow.cs` (`GetTargetExpandedWidth` / `GetTargetExpandedHeight`) and `Models/NotchConfig.cs` (`MaxLogicalWidth` / `MaxLogicalHeight` headroom) keeping collapsed `168×33 px` and Music `380×152 px` while giving rich tabs NotchPixel proportions (`Web` / `Notifications`: `424×232`, `Controls`: `424×206`, `Clipboard`: `424×198`, `Widgets` / `Agents`: `424×196`, `Calls`: `424×178`, `Launcher`: `424×166`, `Shelf`: `424×162`, scaled by `OpenSizePercent`).

  * Tightened bottom squircle curvature (`1.16f`, `sk = 0.48f`) paired with corner-safe `padX` (`16–18 px`) and `bottomPad` (`>= 16 px` on tall panels), cached crisp `Lucide` vector SVG paths (`s_lucidePaths` / `DrawLucideIcon`), and confined the top-right Palette button strictly to `Music`.

  * Redesigned **Controls** (vertical capsule sliders + stacked badge tiles with zero label truncation + pill Power bar), **Widgets** (2×2 grid + centered floating Bell shortcut + battery track), **Web Drawer** (3×2 horizontal pill grid with dashed `+ Add a site`), **Clipboard** (semantic top card bands, non-overlapping pin/timestamp, solid active filter pills), **Shelf** (solid off-white `Send to phone` pill + middle-ellipsis extension preservation), **Launcher** (`4` Lucide tool pills + `6` dashed square `+ Add` slots), **Agents** (`3`-row terminal cards + summary strip), and **Calls** (concentric green/red mute ring + device meter strips).

  * Verified clean build (`0` warnings, `0` errors), inspected offscreen `2×` PNG renders of all 10 tabs, and confirmed live `MyNotch.exe` launch + loopback API response (`{"ok":true}`) with zero runtime exceptions.

* **2026-12-14 — PC Deck Subsystem Built with Neon Collaboration (`PcDeckService.cs`, `NotchConfig.cs`, `NotchFeatureModels.cs`, `NotchRenderer.cs`, `NotchRenderer.Modules.cs`, `NotchWindow.cs`, `SettingsWindow.xaml(.cs)`, `App.xaml.cs`):**

  * Reviewed Neon's Chrome proposal & Canvas draft, identified key flaws (outdated 5-tab renderer/window compile errors, Mask-0 `SimpleQrEncoder`, unauthenticated `/art`/`/icon`, cross-thread UI races, 1-byte blocking HTTP reader, `Ctrl+Alt+M` hotkey mic-mute hack, multi-touch `touchend` misfires, missing telemetry/seek/launcher slots), collaborated with Neon on fixes, and built the unified subsystem.

  * Added `PcDeckService` (`TcpListener` HTTP + RFC 6455 WebSocket, 0% CPU when off), 90s 6-char QR pairing (`/p/<code>`), explicit `Allow`/`Deny` PC approval in the notch, SHA-256 hashed 256-bit persistent device tokens (`pc_deck_devices.json`), locked `/`/`/ws`/`/art`/`/icon` auth, immutable `DeckSnapshot` telemetry (`cpu`, `ram`, `netDownMbps`, `battery`, `volume`, `muted`, `micMuted`, `isRecording`, media seek/position), direct Core Audio mic mute + Launcher/Taskbar/Media hooks, and fullscreen landscape PWA (`Now`, multi-touch/double-tap-drag `Pad`, `Apps`, `Modes` incl. `Present` timer, `PC` power).

  * Wired `NotchTab.Deck`, `EnableDeckModule` in Settings, `DrawDeckTab` using verified `QrCodeEncoder.DrawOnCanvas`, and collapse hold while QR/approval is open.

* **2026-12-14 — Vertical "Send to your phone" QR Popover, Reference Shelf Icons & Phone Web UI (`PhoneQrPopoverWindow.cs`, `FileShelfService.cs`, `NotchRenderer.Modules.cs`, `NotchWindow.cs`, `App.xaml.cs`):**

  * Built standalone vertical layered QR popover (`PhoneQrPopoverWindow`) anchored beneath the Shelf's `Send to phone` pill extending cleanly below the notch, with a `122×122` scanner-bracketed QR card, live file summary, clickable Wi-Fi URL copy hint, `×`/`Done` close actions, and auto-collapse pinning while open.

  * Upgraded `DrawShelfTab` with rich golden folder icons, Polaroid image frames, filmstrip video & vinyl audio icons, and folded-corner document badges while keeping Shelf items visible beneath the QR popover.

  * Replaced blocking `_dispatcher.Invoke` clipboard reads in `FileShelfService` with non-blocking cached state, added `/state` JSON live refresh, `/favicon.ico`, MIME-aware `/download`, and updated the mobile page to match NotchPixel's dark `"Swap files with <PC>"` layout (`01 FROM THE PC`, `02 TO THE PC` with XHR upload progress, `03 TEXT TO THE PC`).

* **2026-12-14 — Live Mic Metering, Device Switching & In-Memory Camera Mirror (`CallsPrivacyService.cs`, `NotchFeatureModels.cs`, `NotchRenderer.Modules.cs`, `NotchRenderer.cs`, `NotchWindow.cs`, `App.xaml.cs`):**

  * Replaced hardcoded static mic bar with live 30 Hz WASAPI capture peak metering (`IAudioMeterInformation` + `IAudioClient`/`IAudioCaptureClient` stream active only while Calls tab is visible or mic testing, self-filtered from `CapabilityAccessManager` so MyNotch never triggers false privacy flags).

  * Implemented real default input device cycling via `IPolicyConfig.SetDefaultEndpoint`, stereo WAV speaker test chime via `winmm.dll`, and interactive 6-second mic peak check button (`CallsTestMic`).

  * Added WinRT `DeviceInformation` webcam enumeration and real in-memory `MediaCapture`/`MediaFrameReader` horizontal Camera Mirror (`CallsToggleCameraPreview`) inside the Calls panel, immediately releasing the webcam hardware when closed or leaving the tab.

* **2026-12-15 — Top-Edge Gap Control, Cross-DPI Monitor Switching, Compact Web Drawer & Notification Icon Polish (`NotchConfig`, `SettingsWindow`, `MonitorService`, `NotchWindow`, `WebDrawerService`, `NotificationReminderService`, `NotchRenderer`):**

  * Added `NotchTopGap` (`0..40 px`) alongside `IslandTopGap` so "Distance from top edge" works smoothly in both Notch and Island modes (switching `EffectiveMode` to rounded top corners when pulled down `> 0.5 px` so concave ears never float in mid-air), synced cleanly across mode toggles in Settings.

  * Resolved cross-DPI monitor cutoffs in `NotchWindow.RepositionAndResize()` / `ApplyDpiChange()` (`MonitorService` `GetDpiForMonitor` per-monitor `DpiScale` resolved before moving, `_inMonitorMove` guard preventing synchronous `WM_DPICHANGED` stale-size races, single `SetWindowPos`, optical backdrop reset, and `RenderCurrentFrame()`).

  * Updated `WebDrawerService.OpenSite` to launch `--app` windows at `--window-size=392,660` and enforce compact `392×660` mobile-drawer dimensions on newly opened visible `Chrome_WidgetWin_1` windows anchored beneath the notch on the active monitor while preserving existing browser logins.

  * Added `NormalizeExtractedIconBitmap` (96px logo extraction + transparent margin trimming + `PrivateExtractIcons` 64px PE fallback), enlarged `36×36` notification squircle badges with curated brand vectors (`WhatsApp`, `Snipping Tool`, `Instagram`, `Discord`, `Spotify`, `Chrome/Edge`, etc.), and moved the launch-app `↗` indicator cleanly beside `×` so it never overlaps the app icon.

* **2026-12-14 — PC Deck Audit with Neon, NotchPixel Deck QR/Frosted PWA Upgrade & Enlarged Pure-Black Phone QR Popover (`PcDeckService`, `PhoneQrPopoverWindow`, `QrCodeEncoder`, `NetworkFirewallHelper`, `NotchRenderer(.Modules)`, `NotchWindow`, `App`):**

  * Enlarged `PhoneQrPopoverWindow` (`232×388`, `186×186` QR with `quietZone = 2`), locked card background strictly to pure opaque black across all surface themes, fixed Z-order burial behind `NotchWindow` (`GWLP_HWNDPARENT` owner + ignoring own-process windows in `EnsureTopmostIfBuried` + `TopmostAsserted`), and added `NetworkFirewallHelper` read-only Public-profile firewall detection + `Firewall blocks Public Wi-Fi · Allow` pill.

  * Audited implemented PC Deck code directly with Neon in Chrome and aligned with official NotchPixel Deck screenshots (`steps/152`, `steps/160`, `steps/169`, `steps/171`, `steps/58–64`):

    * Redesigned `DrawDeckTab` (`226` logical px tall) with 2-column full-height QR split (`~152×152` white QR box on right + large `482  915` 6-digit code on left), solid white `+ Add phone` / `Allow` pills, vector check/power icons, cyan-pixel connected rows, and clickable firewall alert pill.

    * Hardened `PcDeckService`: 6-digit numeric pairing codes, `pollSecret` + 20s idempotent `/pair-status` cache, WS ping/pong + 35s stale client prune + continuation frame assembly, stuck left-button release on WS disconnect / `touchcancel` / `visibilitychange`, `\r`/`\n` -> `VK_RETURN` translation, sleep/wake & Wi-Fi IP refresh hooks, true muted volume telemetry, and portrait-first + landscape-responsive Frosted/Dark/Light PWA with blurred `/art` backdrop, cyan dot-matrix touchpad ripple, HTML-safe DOM diffing, and slider cooldowns.

* **2026-12-14 — Notch Silhouette & Rim Border Refinement (`NotchRenderer.cs`):**

  * Replaced diagonal asymmetric theme rims and unclipped edge strokes with unified `DrawShellBorder()` (strictly inside-clipped `_pillPath` inner bevel across all 10 presets + `CandyGlass` horizontal prism modulated by symmetric vertical bezel ear fade + whisper-thin lower outer contrast contour below concave ears).

  * Updated `BuildShellPath()` so concave top-bezel ears meet `y = t` tangentially without top-edge clipping, preserve smooth ears down to `10 px` strip height, and align `LiquidGlassOpticalEffect` symmetric edge catchlight to squircle corner curvature.

* **2026-12-15 — Top-Edge Gap Control, Cross-DPI Monitor Switching, Compact Web Drawer & Notification Icon Polish (`NotchConfig`, `SettingsWindow`, `MonitorService`, `NotchWindow`, `WebDrawerService`, `NotificationReminderService`, `NotchRenderer`):**

  * Added `NotchTopGap` (`0..40 px`) alongside `IslandTopGap` so "Distance from top edge" works smoothly in both Notch and Island modes (switching `EffectiveMode` to rounded top corners when pulled down `> 0.5 px` so concave ears never float in mid-air), synced cleanly across mode toggles in Settings.

  * Resolved cross-DPI monitor cutoffs in `NotchWindow.RepositionAndResize()` / `ApplyDpiChange()` (`MonitorService` `GetDpiForMonitor` per-monitor `DpiScale` resolved before moving, `_inMonitorMove` guard preventing synchronous `WM_DPICHANGED` stale-size races, single `SetWindowPos`, optical backdrop reset, and `RenderCurrentFrame()`).

  * Updated `WebDrawerService.OpenSite` to launch `--app` windows at `--window-size=392,660` and enforce compact `392×660` mobile-drawer dimensions on newly opened visible `Chrome_WidgetWin_1` windows anchored beneath the notch on the active monitor while preserving existing browser logins.

  * Added `NormalizeExtractedIconBitmap` (96px logo extraction + transparent margin trimming + `PrivateExtractIcons` 64px PE fallback), enlarged `36×36` notification squircle badges with curated brand vectors (`WhatsApp`, `Snipping Tool`, `Instagram`, `Discord`, `Spotify`, `Chrome/Edge`, etc.), and moved the launch-app `↗` indicator cleanly beside `×` so it never overlaps the app icon.

* **2026-12-14 — PC Deck Audit with Neon, NotchPixel Deck QR/Frosted PWA Upgrade & Enlarged Pure-Black Phone QR Popover (`PcDeckService`, `PhoneQrPopoverWindow`, `QrCodeEncoder`, `NetworkFirewallHelper`, `NotchRenderer(.Modules)`, `NotchWindow`, `App`):**

  * Enlarged `PhoneQrPopoverWindow` (`232×388`, `186×186` QR with `quietZone = 2`), locked card background strictly to pure opaque black across all surface themes, fixed Z-order burial behind `NotchWindow` (`GWLP_HWNDPARENT` owner + ignoring own-process windows in `EnsureTopmostIfBuried` + `TopmostAsserted`), and added `NetworkFirewallHelper` read-only Public-profile firewall detection + `Firewall blocks Public Wi-Fi · Allow` pill.

  * Audited implemented PC Deck code directly with Neon in Chrome and aligned with official NotchPixel Deck screenshots (`steps/152`, `steps/160`, `steps/169`, `steps/171`, `steps/58–64`):

    * Redesigned `DrawDeckTab` (`226` logical px tall) with 2-column full-height QR split (`~152×152` white QR box on right + large `482  915` 6-digit code on left), solid white `+ Add phone` / `Allow` pills, vector check/power icons, cyan-pixel connected rows, and clickable firewall alert pill.

    * Hardened `PcDeckService`: 6-digit numeric pairing codes, `pollSecret` + 20s idempotent `/pair-status` cache, WS ping/pong + 35s stale client prune + continuation frame assembly, stuck left-button release on WS disconnect / `touchcancel` / `visibilitychange`, `\r`/`\n` -> `VK_RETURN` translation, sleep/wake & Wi-Fi IP refresh hooks, true muted volume telemetry, and portrait-first + landscape-responsive Frosted/Dark/Light PWA with blurred `/art` backdrop, cyan dot-matrix touchpad ripple, HTML-safe DOM diffing, and slider cooldowns.

* **2026-12-14 — Notch Silhouette & Rim Border Refinement (`NotchRenderer.cs`):**

  * Replaced diagonal asymmetric theme rims and unclipped edge strokes with unified `DrawShellBorder()` (strictly inside-clipped `_pillPath` inner bevel across all 10 presets + `CandyGlass` horizontal prism modulated by symmetric vertical bezel ear fade + whisper-thin lower outer contrast contour below concave ears).

  * Updated `BuildShellPath()` so concave top-bezel ears meet `y = t` tangentially without top-edge clipping, preserve smooth ears down to `10 px` strip height, and align `LiquidGlassOpticalEffect` symmetric edge catchlight to squircle corner curvature.

* **2026-12-14 — File Shelf QR Scanner Fix & 5-Surface Polish (`QrCodeEncoder.cs`, `FileShelfService.cs`, `NotchRenderer.Modules.cs`, `App.xaml.cs`, `NotchRenderer.cs`, `SettingsWindow.xaml.cs`):**

  * Fixed blank/unscannable File Shelf QR codes: added crisp cached vector rendering (`QrCodeEncoder.DrawOnCanvas` with 4-module ISO quiet zone and pixel-snapped modules), prevented stale `_imagePaint.Color` alpha washout, fixed `Close QR` white-on-white ink contrast on light accents, kept LAN transfer active across hover collapses (`App.xaml.cs`), and scored real Wi-Fi/Ethernet NICs ahead of virtual/VPN adapters in `FileShelfService.GetLocalWifiIp()`.

  * Polished the 5 requested surface themes (`Rosé`, `Sakura`, `Lavender`, `Peach`, `Candy glass`) with multi-stop edge rims, layered radiance/gloss overlays, bespoke motif ambience (rose pearls, sakura petals, lavender 4-point starlight, peach sunset bokeh, candy iridescent aurora), and synced Settings chip swatches.

* **2026-12-14 — File Shelf QR Scanner Fix & 5-Surface Polish (`QrCodeEncoder.cs`, `FileShelfService.cs`, `NotchRenderer.Modules.cs`, `App.xaml.cs`, `NotchRenderer.cs`, `SettingsWindow.xaml.cs`):**

  * Fixed blank/unscannable File Shelf QR codes: added crisp cached vector rendering (`QrCodeEncoder.DrawOnCanvas` with 4-module ISO quiet zone and pixel-snapped modules), prevented stale `_imagePaint.Color` alpha washout, fixed `Close QR` white-on-white ink contrast on light accents, kept LAN transfer active across hover collapses (`App.xaml.cs`), and scored real Wi-Fi/Ethernet NICs ahead of virtual/VPN adapters in `FileShelfService.GetLocalWifiIp()`.

  * Polished the 5 requested surface themes (`Rosé`, `Sakura`, `Lavender`, `Peach`, `Candy glass`) with multi-stop edge rims, layered radiance/gloss overlays, bespoke motif ambience (rose pearls, sakura petals, lavender 4-point starlight, peach sunset bokeh, candy iridescent aurora), and synced Settings chip swatches.

* **2026-12-14 — OpenPixel Surface Parity, Multi-Theme Optical Blur/Opacity, & Settings Swatch Contrast Fix (`NotchTheme.cs`, `NotchWindow.cs`, `NotchRenderer.cs`, `SettingsWindow.xaml(.cs)`):**

  * **Unlocked Optical Blur & Opacity Across All Translucent Surfaces (`NotchWindow.cs`, `NotchRenderer.cs`, `LiquidGlassSurface.cs`):** Removed the `ThemePreset == Glass`-only restriction in `WantsOpticalRefraction()` and `Render()` so `Glass`, `CandyGlass`, `Acrylic`, `Rosé`, `Lavender`, `Peach`, and `Sakura` all receive live DXGI/BitBlt desktop blur + configurable `GlassBlurRadius` (`2..34 px`) and `GlassOpacityPercent` (`8..100%`) with preset-tuned `uBezelStr` refraction (`1.0f` Glass, `0.92f` CandyGlass, `0.25f` Acrylic, `0.45f` Soft Themes).

  * **Matched OpenPixel Palettes & Animated Theme Ambience (`NotchTheme.cs`, `NotchRenderer.cs`):** Aligned all 10 presets with OpenPixel's `SurfaceTheme` palette (`Rosé` velvet plum `#3A172B` + rising `#FF8FB1` orbs + `#E8B4A0` rim; `Sakura` velvet twilight `#2C1522` + falling `#FFC4D2` cherry petals; `Lavender` twinkling starlight; `Peach` warm bokeh lanterns; `CandyGlass` pink-prism translucency).

  * **Settings Card Text & Header Layout (`SettingsWindow.xaml(.cs)`):** Bound surface card labels to `TextPrimaryBrush` (`media_1797245103588` fix), switched Settings header to a responsive `Grid` so `Keep Island Open` never truncates, kept adaptive window chrome crisp on velvet `Sakura`, and synced `GlassBlurSlider.IsEnabled` on swatch switch.

* **2026-12-14 — Fullscreen Top-Edge Handle Screenshot Fix & Reference Polish (`FullscreenMonitorService.cs`, `NotchWindow.cs`, `NotchRenderer.cs`):**

  * **Fullscreen Screenshot Overlay Fix (`Services/FullscreenMonitorService.cs`, `Windowing/NotchWindow.cs`):** Ignored `ScreenClippingHost`, `SnippingTool`, `ShareX`, and `Greenshot` overlays inside `EvaluateNow()` and `IsCandidateFullscreenWindow()` so screenshot overlays never re-trigger `EnsureTopmostIfBuried()` or collapse an open notch into the top-edge handle. Added `IsScreenshotClickThroughActive()` (`HTTRANSPARENT` during `WM_NCHITTEST` and suppressing hover-expand / `TIMER_COLLAPSE` while snipping), kept collapsed `92×5` `TopEdgeHandle` bars excluded from captures (`WDA_EXCLUDEFROMCAPTURE`) during screenshots on `Auto`, and cleanly resumed normal hover collapse only after the screenshot overlay closes.

  * **Reference Visual Polish (`Rendering/NotchRenderer.cs`):** Removed the unwanted rounded-square stroke around non-placeholder album art (cleaning Chrome/transparent cover art badges), added a dark 1.6px cutout contour behind the frosted Music app badge, and compacted the top-left `Lyrics` pill (`42px`) so the top navigation bar stays evenly centered at compact widths.

* **2026-12-14 — Auto-Screenshot Glass Switcher, Justified Corners, Surface Differentiation & Settings Management Polish:**

  * **Hidden Auto-Screenshot Capture Switcher (`Services/QuickControlsService.cs`, `Windowing/NotchWindow.cs`, `Windowing/TaskbarWindow.cs`, `App.xaml.cs`):** Intercepted `VK_SNAPSHOT` (PrintScreen) and `Win+Shift+S` at high priority in `OnLowLevelKeyboard`, calling `ActivateTemporaryScreenshotVisibility()` to switch instantaneously (`WDA_NONE` + DWM `HostBackdropBrush`) on `Auto (Liquid Glass)`, hold while `ScreenClippingHost` / `SnippingTool` / `ShareX` / `Greenshot` stays open (`TIMER_SCREENSHOT_RESTORE`), and seamlessly restore optical refraction afterward.

  * **Justified Corners & Differentiated Surfaces (`Rendering/NotchRenderer.cs`, `Models/NotchTheme.cs`):** Updated `BuildShellPath` with tighter MacBook concave shoulders (`0.48f` / `0.46f`, `-0.5f` top sub-pixel seal) and smoother Apple continuous squircles (`1.26×`, `0.42f`). Differentiated **Acrylic** (cached monochrome micro-noise frost + soft rim), **Candy Glass** (diagonal prism `#FF7AD9 -> #7C8CFF -> #5CE1E6` + top gloss + iridescent rim), **Graphite** (satin gradient + contour), **Black** (bottom/Island hairline), light **Sakura** (`#E6FFF0F5`), and `IsLightTheme > 0.52f` ink polarity.

  * **Settings UI & Management (`UI/SettingsWindow.xaml(.cs)`, `Windowing/TrayIcon.cs`):** Replaced text surface buttons with `CreateSurfaceCardTemplate` visual swatch cards, added header **`Keep Island Open`** quick toggle (`HeaderPinOpenCheck`), added **Export Profile**, **Import Profile**, and **Save Diagnostics Report** management buttons, and clarified taskbar recovery in the tray menu.

* **2026-12-14 — Auto-Screenshot Glass Switcher, Justified Corners, Surface Differentiation & Settings Management Polish:**

  * **Hidden Auto-Screenshot Capture Switcher (`Services/QuickControlsService.cs`, `Windowing/NotchWindow.cs`, `Windowing/TaskbarWindow.cs`, `App.xaml.cs`):** Intercepted `VK_SNAPSHOT` (PrintScreen) and `Win+Shift+S` at high priority in `OnLowLevelKeyboard`, calling `ActivateTemporaryScreenshotVisibility()` to switch instantaneously (`WDA_NONE` + DWM `HostBackdropBrush`) on `Auto (Liquid Glass)`, hold while `ScreenClippingHost` / `SnippingTool` / `ShareX` / `Greenshot` stays open (`TIMER_SCREENSHOT_RESTORE`), and seamlessly restore optical refraction afterward.

  * **Justified Corners & Differentiated Surfaces (`Rendering/NotchRenderer.cs`, `Models/NotchTheme.cs`):** Updated `BuildShellPath` with tighter MacBook concave shoulders (`0.48f` / `0.46f`, `-0.5f` top sub-pixel seal) and smoother Apple continuous squircles (`1.26×`, `0.42f`). Differentiated **Acrylic** (cached monochrome micro-noise frost + soft rim), **Candy Glass** (diagonal prism `#FF7AD9 -> #7C8CFF -> #5CE1E6` + top gloss + iridescent rim), **Graphite** (satin gradient + contour), **Black** (bottom/Island hairline), light **Sakura** (`#E6FFF0F5`), and `IsLightTheme > 0.52f` ink polarity.

  * **Settings UI & Management (`UI/SettingsWindow.xaml(.cs)`, `Windowing/TrayIcon.cs`):** Replaced text surface buttons with `CreateSurfaceCardTemplate` visual swatch cards, added header **`Keep Island Open`** quick toggle (`HeaderPinOpenCheck`), added **Export Profile**, **Import Profile**, and **Save Diagnostics Report** management buttons, and clarified taskbar recovery in the tray menu.

* **2026-12-14 — True Optical Liquid Glass Activation & Shader Upgrade + Custom Start Menu & Calendar/Quick Settings Taskbar Popouts:**

  * **Liquid Glass Optical Refraction (`Windowing/NotchWindow.cs`, `Rendering/NotchRenderer.cs`, `Rendering/CompositionGlassHost.cs`, `Rendering/LiquidGlassSurface.cs`, `Services/DxgiOpticalBackdropService.cs`, `Models/NotchConfig.cs`, `UI/SettingsWindow.xaml`):** Enabled `DxgiOpticalBackdropService` + `LiquidGlassOpticalEffect` by default when `ThemePreset == Glass && CaptureVisibility == Auto` (with `ConfigVersion = 11` migration unlocking `Auto` + crystal Glass defaults, plus an automatic `BitBlt` initial-seed/multi-adapter fallback when DXGI returns `WaitTimeout`). Tuned `LiquidGlassOpticalEffect` and `LiquidGlassSurface` to pull surrounding edge details crisply into the `18px` curved glass bezel (`+n` optical wrap with razor-sharp `uSharp` rim, `2.2px` chromatic dispersion, TIR separation groove, and `2px` outer catchlight without cloudy rim haze), and kept `DrawAlbumArtBackdrop` / radial bloom clear on optical Glass.

  * **Floating Taskbar Custom Start Menu + Tray/Calendar Popout (`Services/TaskbarAppService.cs`, `Windowing/TaskbarPopoutWindow.cs`, `Windowing/TaskbarWindow.cs`, `App.xaml.cs`):** Added background Start Menu `.lnk` + essentials catalog discovery & power actions (`Lock`, `Sleep`, `Restart`, `Shutdown`), a frameless layered `TaskbarPopoutWindow` (`StartMenu` with search filtering, keyboard navigation, pinned grid, scrollable All Apps, user badge, Settings & expandable Power strip; `CalendarQuick` with live Media/Focus telemetry header, Wi-Fi/BT/DND/Night Light toggles, draggable Volume & Brightness/Power Mode sliders, and interactive monthly Calendar), and wired the Dock Start button, Wi-Fi/Speaker tray cluster, Bell alerts badge, and Clock directly in `TaskbarWindow` & `App.xaml.cs`.

* **2026-12-14 — Counter-Review Audit & Hardening Fixes (`FileShelfService`, `ClipboardHistoryService`, `AgentsLoopbackService`, `CallsPrivacyService`, `NotchConfig`, `NotchRenderer(.Modules)`, `NotchWindow`, `SettingsWindow`):**

  * Replaced `HttpListener` in `Services/FileShelfService.cs` with a non-admin `TcpListener` HTTP/1.1 LAN responder (`_filesLock` thread safety, unique destination collision handling, and `DispatcherPriority.Background` deferred `SKImage` disposal via `RetireImageAsync`).

  * Fixed `SKImage` disposal-during-render races in `Services/ClipboardHistoryService.cs`, cached Core Audio device enumeration + COM release in `Services/CallsPrivacyService.cs`, moved `Process.GetProcesses()` scanning to `Task.Run` and added `400 Bad Request` on invalid JSON in `Services/AgentsLoopbackService.cs`, and normalized `RestingFace` fallback to `RestingFace.Brand` in `Models/NotchConfig.cs`.

  * Fixed dynamic index hover highlighting (`HoveredIndex` across `DrawWebTab` / `DrawLauncherTab`), expired clipboard-badge clearing (`ShouldRunProgressTimer`), enabled-tab validation (`UpdateConfig`), concave top-ear `CreateEllipticRgn` `RGN_DIFF` click-through cutouts in `Windowing/NotchWindow.cs`, and General Settings search tag coverage (`Tag="startup launch default tab start"`).

  * Verified clean build (`0` warnings, `0` errors) and live smoke run (`POST http://127.0.0.1:47823/agent` → `200`, invalid JSON → `400`, zero crashes in `%LocalAppData%\MyNotch\logs\app.log`).

* **2026-12-14 — Complete NotchPixel Redesign, 10-Module Suite, Geometry & Performance Optimization:**

  * **Shape, Dimensions & Glass Perfection (`Models/NotchConfig.cs`, `Rendering/NotchRenderer.cs`):** Restored user's `168×33 px` collapsed / `380×152 px` expanded (`ConfigVersion = 10`) defaults; unified `Notch` & `Island` bottom corners to Apple continuous squircles (`1.34×`, `k = 0.38`) with smooth `0.4477` concave top ears; replaced the 6-strip ribbed album backdrop with smooth anisotropic horizontal color streaks (`CreateBlur(38, 7)`); added NotchPixel's inline footer **Speaker + Volume slider** inside the Music card.

  * **Performance Optimizations (`Services/MonitorService.cs`, `Windowing/TaskbarWindow.cs`):** Cached `EnumDisplayMonitors` output with 5s TTL + `WM_DISPLAYCHANGE` invalidation (eliminating per-frame P/Invokes during 60–240Hz spring animations); cached `TaskbarWindow` drop-shadow `SKImageFilter`s instead of allocating/disposing per frame.

  * **Full 10-Module NotchPixel Parity (`Rendering/NotchRenderer.Modules.cs`, `Rendering/QrCodeEncoder.cs`, `Services/ClipboardHistoryService.cs`, `Services/FileShelfService.cs`, `Services/CallsPrivacyService.cs`, `Services/FocusTimerService.cs`, `Services/LauncherCaptureService.cs`, `Services/AgentsLoopbackService.cs`, `Services/WebDrawerService.cs`, `Windowing/NotchWindow.cs`, `App.xaml.cs`, `UI/SettingsWindow.xaml(.cs)`):** Implemented & wired **Web Drawer**, **AI Agents + `127.0.0.1:47823` loopback API**, **File Shelf (`WM_DROPFILES`) + LAN Wi-Fi QR Phone Transfer**, **DPAPI Clipboard History**, **2×2 Widgets + Focus Timer** (with resting pill countdown), **Launcher & Capture** (`Screenshot`, `Snip`, `Record` `REC` pill, Eyedropper `Color`, 6 shortcut slots), **Calls & `Ctrl+Alt+M` Global Mic Mute + Privacy Sensor Dot**, and configurable module toggles in Settings.

* **2026-12-13 — OpenPixel-Style macOS Liquid Glass Dock Upgrades (`Services/TaskbarAppService.cs`, `Windowing/TaskbarWindow.cs`):**

  * Upgraded `TaskbarAppService` with `PrivateExtractIcons` 64×64 clean icons (no shortcut arrows), `WindowTitle` tracking, `PrintWindow(PW_RENDERFULLCONTENT)` downscaled live window thumbnail capture (`GetWindowPreview` cached per HWND for 350ms), and `ActivateOrLaunch(..., forceFocus: true)`, while retaining shell-class filtering, UWP `ApplicationFrameWindow` child resolution, zero-leak `SKImage.FromPixelCopy`, `SetEnabled(bool)`, and the detached `--taskbar-watchdog <pid>` process.

  * Upgraded `TaskbarWindow` (`MyNotchLiquidGlassTaskbar`) with live desktop backdrop capture behind the dock (`CaptureBackdropBehindDock` + Skia blur + vibrancy matrix synced to `GlassBlurRadius`, `GlassOpacityPercent`, and `CaptureVisibility`), macOS specular top-edge sheen, cursor-tracking radial hover wave + `3.5 px` whole-dock hover lift, `1.46x` cosine icon magnification + per-icon elevation shadow, sticky `224×148` live hover preview cards with inline close button, themed Liquid Glass right-click context menu, Bell notification center button, and overflow-safe icon budget + stationary cursor idle settle (`0%` CPU).

* **2026-12-13 — Floating Glass Taskbar On/Off Toggle (`Models/NotchConfig.cs`, `UI/SettingsWindow.xaml(.cs)`, `Windowing/TrayIcon.cs`, `Services/TaskbarAppService.cs`, `Windowing/TaskbarWindow.cs`, `App.xaml.cs`):**

  * Added persisted `EnableGlassTaskbar` (`true` default) in `NotchConfig` and a **Floating Glass Taskbar** toggle card (`EnableGlassTaskbarCheck`) under Settings > General (searchable via `taskbar` / `dock`).

  * Added **Toggle Floating Taskbar** to the tray right-click menu (`TrayIcon.ToggleTaskbarRequested` -> `App.ToggleTaskbar()`), keeping an open `SettingsWindow` synchronized via `SyncTaskbarEnabled()`.

  * Added `TaskbarAppService.SetEnabled(bool)` and `TaskbarWindow.SetEnabled(bool)` so turning the dock off stops dock timers (`0%` CPU), hides `MyNotchGlassTaskbarHost`, and immediately restores the native Windows taskbar (`Shell_TrayWnd` / `Shell_SecondaryTrayWnd`), while turning it back on re-hides the native taskbar and shows the glass dock.

* **2026-12-13 — Floating Liquid Glass Taskbar Dock (`Services/TaskbarAppService.cs`, `Windowing/TaskbarWindow.cs`, `Services/FullscreenMonitorService.cs`, `App.xaml.cs`):**

  * Implemented `TaskbarAppService` to enumerate taskbar-eligible live windows (filtering shell classes like `Progman`/`WorkerW`/`CoreWindow` and resolving hosted `ApplicationFrameWindow` child UWP apps), extract and cache 48px BGRA native icons (`RenderHIconToSkImage` via `SKImage.FromPixelCopy` with legacy non-alpha mask fallback), persist pinned apps in `%AppData%\MyNotch\taskbar_pins.json`, and hide/restore `Shell_TrayWnd` + `Shell_SecondaryTrayWnd` via a detached zero-CPU `--taskbar-watchdog <pid>` process (using the `Local\MyNotch_MainInstance` mutex to avoid clean-restart races and without PowerShell/`-EncodedCommand`).

  * Implemented `TaskbarWindow` (`MyNotchGlassTaskbarHost`) using `UpdateLayeredWindow` + SkiaSharp (`Subpixel = true`, `DefWindowProc` `CharSet.Unicode`) centered on `MonitorService.GetTargetMonitor(_config.MonitorDeviceName)` with live DPI scaling, `_config.GlassOpacityPercent` & `CaptureVisibility` (`WDA_NONE` / `WDA_EXCLUDEFROMCAPTURE`) sync, cosine icon magnification + capped icon width budget (never overlapping clock/controls), cursor-tracked idle settle (`0%` CPU when resting), Start menu button, 1s-synced Clock/Date pill (left-click Notifications, right-click toggles native Windows taskbar), Show Desktop sliver, and hover tooltips.

  * Added `IsTrueFullscreenActive` / `TrueFullscreenChanged` in `FullscreenMonitorService` and wired `_taskbarService` and `_taskbarWindow` into `App.xaml.cs` so the floating dock stays visible alongside maximized windows (when the notch is in `TopEdgeHandle` mode) and auto-hides only for true fullscreen apps/videos/games.

* **2026-12-13 — Fix Runtime `Math.Clamp` Crash, Compact Notification Scrolling & Transient Repaints (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):**

  * Fixed the `ArgumentException` crash (`'39.085716' cannot be greater than 34.97143`) reported during mid-expand spring animation in `DrawExpandedNowPlaying` by computing `maxArt = MathF.Max(minArt, ...)` before `Math.Clamp`, and added matching `MathF.Max` bounds guards in `DrawOpticalLiquidGlass` (`uRadius` clamp during `TopEdgeHandle` collapse) and `DrawExpandedEmptyMusic` (responsive compact pill height and centered layout down to `140 px`).

  * Added `NotchWindow.GetNotificationsVisibleCount()` (`2` rows when compact, `3` otherwise) so `WM_MOUSEWHEEL` and feed bounds sync cleanly with smaller expanded heights.

  * Updated `WM_SETCURSOR` in `NotchWindow.cs` to show `IDC_HAND` across all interactive controls (`cursorHit != NotchControlId.None`), added `_transientAnimUntilTicks` / `BumpTransientAnimation()` so album cover crossfades (`0.28s`) and `"Copied ✓"` expirations repaint even when playback or notification feed is idle, and avoided an unnecessary height re-trigger when closing empty sessions unless lyrics were open.

* **2026-12-13 — Fix Runtime `Math.Clamp` Crash, Compact Notification Scrolling & Transient Repaints (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):**

  * Fixed the `ArgumentException` crash (`'39.085716' cannot be greater than 34.97143`) reported during mid-expand spring animation in `DrawExpandedNowPlaying` by computing `maxArt = MathF.Max(minArt, ...)` before `Math.Clamp`, and added matching `MathF.Max` bounds guards in `DrawOpticalLiquidGlass` (`uRadius` clamp during `TopEdgeHandle` collapse) and `DrawExpandedEmptyMusic` (responsive compact pill height and centered layout down to `140 px`).

  * Added `NotchWindow.GetNotificationsVisibleCount()` (`2` rows when compact, `3` otherwise) so `WM_MOUSEWHEEL` and feed bounds sync cleanly with smaller expanded heights.

  * Updated `WM_SETCURSOR` in `NotchWindow.cs` to show `IDC_HAND` across all interactive controls (`cursorHit != NotchControlId.None`), added `_transientAnimUntilTicks` / `BumpTransientAnimation()` so album cover crossfades (`0.28s`) and `"Copied ✓"` expirations repaint even when playback or notification feed is idle, and avoided an unnecessary height re-trigger when closing empty sessions unless lyrics were open.

* **2026-12-13 — Unlock Full Expanded Width/Height Sync & Padding Margins (`Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`, `Rendering/NotchRenderer.cs`):**

  * Removed the artificial minimum floors (`488f` / `520f` width and `194f` / `226f` / `280f` height) in `NotchWindow.GetTargetExpandedWidth()` and `GetTargetExpandedHeight()` so the full `340..760 px` width and `140..360 px` height ranges (plus `Open size %`) apply directly in sync across all 4 tabs.

  * Added guaranteed `WindowSafeMarginX` (`Max(ShadowPadding * 2, EffectiveFilletRadius * 2 + 28) + 36`) and `WindowSafeMarginY` (`ShadowPadding * 2 + 36`) in `NotchConfig` and clamped `earsRect` safely inside `0.._winW` / `0.._winH` in `UpdateInputRegion()` so concave top fillets and spring overshoot never clip at the HWND/swapchain edge.

  * Updated `DrawExpandedNowPlaying`, `DrawStatusTab` (`body.Height < 166f` compact threshold), `DrawControlsTab`, `DrawVerticalControlSlider`, and `DrawControlTile` (automatic compact horizontal tile mode when height `< 76f` or width `< 76f`) in `NotchRenderer.cs` to scale cleanly without overlap down to `340 × 140 px` and up to `760+ × 360+ px`.

* **2026-12-13 — Unlock Full Expanded Width/Height Sync & Padding Margins (`Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`, `Rendering/NotchRenderer.cs`):**

  * Removed the artificial minimum floors (`488f` / `520f` width and `194f` / `226f` / `280f` height) in `NotchWindow.GetTargetExpandedWidth()` and `GetTargetExpandedHeight()` so the full `340..760 px` width and `140..360 px` height ranges (plus `Open size %`) apply directly in sync across all 4 tabs.

  * Added guaranteed `WindowSafeMarginX` (`Max(ShadowPadding * 2, EffectiveFilletRadius * 2 + 28) + 36`) and `WindowSafeMarginY` (`ShadowPadding * 2 + 36`) in `NotchConfig` and clamped `earsRect` safely inside `0.._winW` / `0.._winH` in `UpdateInputRegion()` so concave top fillets and spring overshoot never clip at the HWND/swapchain edge.

  * Updated `DrawExpandedNowPlaying`, `DrawStatusTab` (`body.Height < 166f` compact threshold), `DrawControlsTab`, `DrawVerticalControlSlider`, and `DrawControlTile` (automatic compact horizontal tile mode when height `< 76f` or width `< 76f`) in `NotchRenderer.cs` to scale cleanly without overlap down to `340 × 140 px` and up to `760+ × 360+ px`.

* **2026-12-13 — Media & Synced Lyrics Visual Upgrades (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):**

  * Added album-color resting pill wash + album-tinted visualizer bars, 6-strip optically-distorted expanded Music ambient album backdrop (scaled softly when Live Glass is active so Glass opacity/blur fixes stay intact), translucent frosted media badge, and smooth `0.28s` cubic-eased album cover crossfade + `0.94x -> 1.00x` scale-in transitions (`DrawAnimatedAlbumArt` / `SnapshotCoverForTransition`).

  * Upgraded `DrawInlineLyricsBlock` with a breathing accent gradient drawer, vertical line slide-in, karaoke highlight sweep, and pulsing instrumental dots, and updated `NotchWindow.ShouldRunProgressTimer` (using `_config.AmbientAlbumArtBackground`) while preserving the `Visible in screenshots` `WDA_NONE` capture affinity fix.

* **2026-12-13 — Media & Synced Lyrics Visual Upgrades (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):**

  * Added album-color resting pill wash + album-tinted visualizer bars, 6-strip optically-distorted expanded Music ambient album backdrop (scaled softly when Live Glass is active so Glass opacity/blur fixes stay intact), translucent frosted media badge, and smooth `0.28s` cubic-eased album cover crossfade + `0.94x -> 1.00x` scale-in transitions (`DrawAnimatedAlbumArt` / `SnapshotCoverForTransition`).

  * Upgraded `DrawInlineLyricsBlock` with a breathing accent gradient drawer, vertical line slide-in, karaoke highlight sweep, and pulsing instrumental dots, and updated `NotchWindow.ShouldRunProgressTimer` (using `_config.AmbientAlbumArtBackground`) while preserving the `Visible in screenshots` `WDA_NONE` capture affinity fix.

* **2026-12-13 — Fix Glass Opacity & Glass Blur Sliders + Live Preview Blur (`Rendering/NotchRenderer.cs`, `Rendering/CompositionGlassHost.cs`, `UI/SettingsWindow.xaml(.cs)`):**

  * Removed the `Math.Clamp(alpha * 0.55f, 24f, 76f)` clamp in `NotchRenderer.cs` that froze `Glass` opacity across `8%–17%` (including `12%`) and `55%–100%`; scaled the top vignette and Music tab ambient album-art fill so low opacity stays genuinely clear and `100%` becomes solid.

  * Unlocked the full `2..34 px` `GlassBlurRadius` curve across `NotchRenderer.cs`, `CompositionGlassHost.cs` (`0.8f..34f` D2D sigma), and `DrawOpticalLiquidGlass`, and narrowed the sharp rim mask from `16f` to `8f` (`~4px`) so heavy blur softens the entire notch/pill smoothly.

  * Added a clipped live `VisualBrush` + Gaussian `BlurEffect` backdrop layer behind `MiniPreviewShell` in `SettingsWindow.xaml(.cs)` so both `Glass opacity` and `Glass blur` update live inside the Settings preview card.

* **2026-12-13 — Upgraded Notification Mirror, OTP Auto-Copy, Quick Reminders & Hover-Pause Banners (`Services/NotificationReminderService.cs`, `Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, `App.xaml.cs`):**

  * Integrated `OtpCodeExtractor` for automatic 4–8 digit verification/OTP detection, auto-copy to clipboard, preempting OTP slide-down banners with a `Copy` / `Copied ✓` pill, and inline `Copy {code}` row chips.

  * Added 1.0s live Win32 notification polling with queued banner playback, 4s fingerprint deduplication, hover-pause (`SetBannerHovered` wired via `NotchWindow.BannerHoverChanged` in `App.xaml.cs`), automatic unread badge clearing when opening `NotchTab.Notifications`, clickable open-app rows with per-row `×` dismiss buttons, inline `+5m` / `+15m` / `+30m` quick reminder chips, and scroll indicator.

  * Preserved the `Visible in screenshots` fix in `NotchWindow.cs` (`WantsOpticalRefraction()` and `SyncCaptureAffinity()` keep `WDA_NONE` unless `AlwaysHiddenFromCaptures` is selected).

* **2026-12-13 — Spring Physics, DXGI Optical Refraction & Screenshot Visibility Fix (`Services/DxgiOpticalBackdropService.cs`, `Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):**

  * Added `DxgiOpticalBackdropService` (using `Vortice.Mathematics.Box` + `Vortice.Direct3D11.MapFlags.None`) and integrated damped harmonic spring physics (`StepSpring`, unified wide card sizing) + SkSL `LiquidGlassOpticalEffect` shader into `NotchRenderer` and `NotchWindow`.

  * Fixed `NotchWindow.SyncCaptureAffinity()` and `WantsOpticalRefraction()` so `WDA_EXCLUDEFROMCAPTURE` is only enabled when `CaptureVisibility == AlwaysHiddenFromCaptures` (`_config.ExcludeFromCaptures`). When `Auto (Visible)` or `Visible in screenshots` (`AlwaysVisibleInCaptures`) is selected, the window stays at `WDA_NONE` and renders live GPU `HostBackdropBrush` Crystal Glass via `CompositionGlassHost` so the notch/island appears cleanly in screenshots and recordings.

* **2026-12-13 — Replace Tokyo placeholder with opt-in local area/weather and restore the reference Status layout (`NotchRenderer.cs`, `SystemStatus.cs`, `SystemStatusService.cs`, `LocalWeatherService.cs`, `SettingsWindow.xaml(.cs)`, `App.xaml.cs`):**

  * Rebuilt compact Status into four evenly padded cards for local clock/area, reminders, current weather, and battery; the larger Status layout uses the same reference hierarchy. Removed Tokyo and the unrelated CPU/RAM panels from Status.

  * Added an explicit Settings action for Windows location consent. Uses Windows geolocation, rounds coordinates to three decimal places, queries OpenStreetMap Nominatim for an area name and Open-Meteo for current conditions, and refreshes every 30 minutes only while Status is open. The Settings description names both services and describes the data shared. Microsoft requires location access to be requested from a foreground UI thread, so setup is initiated from the interactive Settings window ([Windows location guidance](https://www.google.com/search?q=https%3A%2F%2Flearn.microsoft.com%2Fen-us%2Fwindows%2Fapps%2Fdevelop%2Fmaps-and-location%2Fget-location)).

  * Kept Music's album-art, transport, and scrubber geometry unchanged after checking its existing corner and footer insets against the supplied reference.

  * Built the normal Debug output with zero warnings and errors and relaunched MyNotch. The computer-use window list did not expose the borderless overlay for a live screenshot, so final spacing was checked against the supplied screenshots and renderer geometry; the first Windows location-permission flow remains user-facing and opt-in.

* **2026-12-13 — Keep Controls sizing local and make notification app icons actionable (`NotchWindow.cs`, `NotchConfig.cs`, `NotchRenderer.cs`, `NotificationReminderService.cs`, `NotchFeatureModels.cs`, `App.xaml.cs`):**

  * Restricted the `520×280` expanded minimum to Quick Controls. Notifications and Status now retain the configured expanded dimensions; compact layouts keep their content usable at the normal `380×152` size.

  * Notification icons use the Windows app logo when available, show a small launch arrow and hand cursor on hover, and launch the matching app through its notification AUMID when clicked. Clicking elsewhere on the notification card retains its existing dismiss action. This follows NotchPixel's published behavior ([updates](https://www.google.com/search?q=https%3A%2F%2Fnotchpixel.com%2Fupdates)).

  * Rebuilt and relaunched the updated Debug app.

* **2026-12-13 — Corrected music-card footer inset for curved corners (`NotchRenderer.cs`):**

  * Moved elapsed/remaining labels inward by `10px` and capped their baseline at the content area's bottom inset. This preserves visible side and bottom breathing room where the card's rounded corners curve inward; inline-lyrics layout keeps its existing spacing.

* **2026-12-13 — Strengthened Controls typography to match the reference (`NotchRenderer.cs`):**

  * Raised the vertical slider value labels and control tile titles to the existing semibold 12px overlay style, made tile subtitles semibold, and increased unselected power-segment label contrast/weight. Kept the main UI typography untouched to avoid changing unrelated pages.

  * Rebuilt the normal Debug output with zero warnings/errors and relaunched MyNotch from `bin/Debug/net10.0-windows10.0.19041.0/MyNotch.exe`.

* **2026-12-13 — Polished Status, Controls, Notifications, and module spacing (`NotchRenderer.cs`, `NotchWindow.cs`, `NotchConfig.cs`):**

  * Applied consistent 18px horizontal, 10px/9px top, 12px navigation-to-content, and 16px bottom insets; aligned the 24px palette target to the navigation icon row.

  * Expanded Controls, Notifications, and Status pages to a `520×280` minimum so vertical sliders, two-row controls, notification cards, and the four-panel Status dashboard fit without compressed text. Controls now use 28px power segments and 6.5px tile gaps; notification rows are 56px high with 8px separation.

  * Rebuilt Status as local clock and Tokyo time, reminder tasks, CPU/RAM, and battery panels. Reminder rows complete through existing actions. Weather is not shown because the project has no weather provider or configured location; the panel displays real system metrics instead of invented conditions.

  * Build verified in an isolated output folder: `0` warnings and `0` errors. The running app was left untouched; verify the visual result by capturing each page after a normal restart.

* **2026-12-13 — Redesigned Quick Controls & Notifications Tabs 1:1 to NotchPixel + App Icon Extraction (`NotchRenderer.cs`, `NotchWindow.cs`, `NotchConfig.cs`, `QuickControlsService.cs`, `NotificationReminderService.cs`, `App.xaml.cs`):**

  * **Sizing (`NotchConfig.cs`, `NotchWindow.cs`):** Dynamically expand to `456×198` min for `Controls` and `Notifications` tabs while keeping `MaxLogicalWidth` (`464 + ShadowPadding*2`) and `MaxLogicalHeight` large enough so content never clips.

  * **Quick Controls 1:1 (`NotchRenderer.cs`, `QuickControlsService.cs`, `NotchWindow.cs`, `App.xaml.cs`):** Replaced horizontal bars with 2 tall vertical pill sliders (Brightness + Volume, bottom-up drag fill via `ComputeVerticalTrackRatio`, `%` label on top, sun/speaker on bottom), `3×2` rounded tile grid (`Wi-Fi`, `Bluetooth`, `Night light` with CloudStore registry toggle, `Focus`, `Mute`, `Battery` live charge/plugged-in readout via `SystemStatusService`), and full-width `Battery | Balanced | Performance` 3-segment power pill bar (`SetPowerMode`).

  * **Notifications 1:1 & Real App Icons (`NotchRenderer.cs`, `NotificationReminderService.cs`, `NotchWindow.cs`):** Replaced header chips + thin rows with 3 stacked `38px` cards featuring `28px` rounded-square app icon + top-right white unread dot, bold title, muted body, right-aligned relative timestamp (`now`/`2m`/`1h`), click-to-dismiss/complete, centered `1-3 of N, scroll for more   Clear all` footer, and mouse-wheel list scrolling (`NotificationScrollOffset`). Added `IShellItemImageFactory` (`shell:AppsFolder\<AUMID>`) + running-process `SHGetFileInfo` EXE icon extraction fallbacks alongside Toast `DisplayInfo.GetLogo` so Store/MSIX (WhatsApp) and Win32 apps show real icons.

* **2026-12-13 — Unified the live Glass tint and softened the rim (`CompositionGlassHost.cs`, `NotchRenderer.cs`):**

  * Removed the dark arithmetic tint from the center-only GPU backdrop. The HostBackdropBrush now feeds both the main pane and edge rim from the same untinted blurred/saturated source; one Skia tint is composited over both, and the rim opacity is reduced to `65%` with a softer, narrower mask.

  * Reduced the extra live-glass dark vignette (`68/18/42` to `22/8/14` alpha) so the desktop colors remain visible through the material. The default Glass settings remain `14%` tint and `4px` blur.

  * Verified a clean build (`0` warnings, `0` errors) using a separate output folder because the running MyNotch process held the normal executable open. Runtime appearance still needs a user screenshot comparison.

  * Research finding: `HostBackdropBrush` is a live backdrop source but does not expose sampled pixels to the app, so genuine lens distortion needs a Windows Graphics Capture/D3D shader path. That is a separate rendering architecture step; do not apply `Transform2DEffect` directly to the host backdrop, which this project already found unsupported.

* **2026-12-13 — Added Quick Controls + Status HUD Pop-ups & Notifications Mirror + Reminders:**

  * **Quick Controls & Status HUD Pop-ups (`Services/CoreAudioService.cs`, `Services/QuickControlsService.cs`, `Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`):** Added `NotchTab.Controls` with live draggable Core Audio Volume + DXVA2 Monitor Brightness sliders, Speaker Mute button, `IPolicyConfig` output endpoint switcher, WinRT `Wi-Fi` & `Bluetooth` radio toggles, `DND`, and `Balanced / Perf / Save` Power Plan cycling. Wired low-overhead `IAudioEndpointVolumeCallback`, `WH_KEYBOARD_LL` (Caps/Num/Scroll Lock only), and `PowerModeChanged` listeners for transient pill HUD pop-ups.

  * **Notifications Mirror & Reminders (`Services/NotificationReminderService.cs`, `Models/NotchFeatureModels.cs`):** Added `NotchTab.Notifications` with `UserNotificationListener` Windows toast mirroring, persistent `%AppData%\MyNotch\reminders.json` scheduling (`+5m`, `+15m`, `+30m` quick chips + Settings custom reminder composer), slide-down alert banners (`Snooze 5m` / `Done` / `Dismiss`), and unread badge dot on the collapsed pill and Bell tab.

  * **Settings & Config (`Models/NotchConfig.cs`, `UI/SettingsWindow.xaml(.cs)`, `App.xaml.cs`):** Expanded `DefaultTabMode` and mouse-wheel cycling across all 4 active tabs (`Music`, `Controls`, `Notifications`, `Status`), added HUD Pop-ups & Notifications/Reminders cards with live test triggers.

* **2026-12-13 — Crystal Liquid Glass Tuning (`CompositionGlassHost.cs`, `NotchRenderer.cs`, `NotchTheme.cs`, `NotchConfig.cs`):**

  * Switched `Glass` preset defaults to crystal-clear glass (`14%` opacity, `~3.5px` blur, `1.35x` saturation; keeping `14–26px` heavy frost for `Acrylic`) with `ConfigVersion = 8` migration.

  * Tightened `CompositionGlassHost` bevel rim (`1.2px` blur, `1.55x` saturation, `18px` stroke mask with `2.5px` blur), added cached `_glassTextShadow` (`(0, 1px, 2.2px, alpha 120)`) on text & icons in `NotchRenderer.cs`, replaced flat white overlay with a top-to-bottom readability vignette (`68 → 18 → 42`), sharpened outer specular rim to `1.0px` peaking at alpha `180`, and styled inner status/footer cards with sheer crystal `22/42` glass fills (`15px` radius).

* **2026-12-13 — Crystal Liquid Glass Tuning (`CompositionGlassHost.cs`, `NotchRenderer.cs`, `NotchTheme.cs`, `NotchConfig.cs`):**

  * Switched `Glass` preset defaults to crystal-clear glass (`14%` opacity, `~3.5px` blur, `1.35x` saturation; keeping `14–26px` heavy frost for `Acrylic`) with `ConfigVersion = 8` migration.

  * Tightened `CompositionGlassHost` bevel rim (`1.2px` blur, `1.55x` saturation, `18px` stroke mask with `2.5px` blur), added cached `_glassTextShadow` (`(0, 1px, 2.2px, alpha 120)`) on text & icons in `NotchRenderer.cs`, replaced flat white overlay with a top-to-bottom readability vignette (`68 → 18 → 42`), sharpened outer specular rim to `1.0px` peaking at alpha `180`, and styled inner status/footer cards with sheer crystal `22/42` glass fills (`15px` radius).

* **2026-12-13 — Migrated Live Glass to GPU `Windows.UI.Composition` `HostBackdropBrush` (`CompositionGlassHost.cs`):**

  * Added `Rendering/CompositionGlassHost.cs` implementing a 3-layer `Windows.UI.Composition` visual tree (`_glassVisual`, `_rimVisual`, `_uiVisual`) with `DwmExtendFrameIntoClientArea(-1)` + `DWMWA_USE_HOSTBACKDROPBRUSH` so live backdrop blur runs on DWM at monitor refresh rate and appears cleanly in screenshots/OBS without `WDA_EXCLUDEFROMCAPTURE`.

  * Implemented Direct2D effect graphs (`D2DGaussianBlurEffect`, `D2DSaturationEffect`, `D2DArithmeticCompositeEffect`, `D2DFloodEffect`) via pure-C# `[GeneratedComInterface]` `IGraphicsEffectD2D1Interop` + `StrategyBasedComWrappers` (removing `Vortice.DirectComposition`, avoiding `Win2D.uwp` UWP CRT dependencies, and keeping `Transform2DEffect` off `HostBackdropBrush` which DWM rejects).

  * Removed `Services/BackdropCaptureService.cs`, `TIMER_BACKDROP`, CPU `BitBlt` polling, and Skia `LiquidGlassEffect` CPU blur; updated `Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`, `Rendering/NotchRenderer.cs`, and `UI/SettingsWindow.xaml(.cs)`.

* **2026-12-13 — Fixed Fullscreen/Maximized Top-Edge Bar Default & Z-Order Guard:**

  * Changed `NotchConfig.PillOnMaximizedWindows` default to `true` and bumped `CurrentConfigVersion` to `7` (`ConfigVersion < 7` migration) in `Models/NotchConfig.cs` so maximized browsers/apps (e.g., Brave, Chrome) reliably collapse into the `92×5` top-edge handle even after Reset Defaults or config saves.

  * Added `EnsureTopmostIfBuried()` in `Windowing/NotchWindow.cs` wired to `FullscreenMonitorService.FullscreenEnsureTopmostRequested` (`Services/FullscreenMonitorService.cs`, `App.xaml.cs`) so the top-edge handle automatically re-asserts topmost Z-order if a fullscreen video or borderless app covers it.

* **2026-12-13 — Fixed Fullscreen/Maximized Top-Edge Bar Default & Z-Order Guard:**

  * Changed `NotchConfig.PillOnMaximizedWindows` default to `true` and bumped `CurrentConfigVersion` to `7` (`ConfigVersion < 7` migration) in `Models/NotchConfig.cs` so maximized browsers/apps (e.g., Brave, Chrome) reliably collapse into the `92×5` top-edge handle even after Reset Defaults or config saves.

  * Added `EnsureTopmostIfBuried()` in `Windowing/NotchWindow.cs` wired to `FullscreenMonitorService.FullscreenEnsureTopmostRequested` (`Services/FullscreenMonitorService.cs`, `App.xaml.cs`) so the top-edge handle automatically re-asserts topmost Z-order if a fullscreen video or borderless app covers it.

* **2026-12-13 — Updated Default Pixel Dimensions (`Models/NotchConfig.cs`):**

  * Set `DefaultCollapsedWidth = 168f`, `DefaultCollapsedHeight = 33f`, `DefaultExpandedWidth = 380f`, `DefaultExpandedHeight = 152f` (with `HorizontalOffset = 0f`, `VerticalOffset = 0f`) so fresh configs and **Reset Defaults** apply the user's preferred dimensions.

* **2026-12-13 — Clean 2-Module Consolidation, Surface Blending, Fillet Sync, Capture & Handle Fixes:**

  * **Cleaned Top Navigation Bar (`Rendering/NotchRenderer.cs`):** Removed unimplemented placeholder icons (`Globe`, `Bell`, `Chat`, `Folder`, `Clipboard`, `Grid`, `Sliders`, `More`, `Headphones`) so the notch cleanly shows only the 2 active modules (`Music`, `Status`) plus `Settings` (and `Lyrics` / `Palette` when applicable).

  * **Synced Concave Fillet Ears with Main Body (`Rendering/NotchRenderer.cs`):** Expanded `DrawAlbumArtBackdrop` horizontally to cover `fillet + 2px`, added `uFillet` top-keepout fade in `LiquidGlassEffect`, and replaced the asymmetric diagonal rim shader with a symmetric vertical gradient that fades out before the top ears so concave fillets never mismatch or form vertical seams.

  * **Fixed Surface Presets & Opacity Blending (`Models/NotchTheme.cs`, `Models/NotchConfig.cs`, `Rendering/NotchRenderer.cs`, `UI/SettingsWindow.xaml.cs`):** Made `GlassOpacityPercent` apply uniformly across all 7 translucent surfaces (`Glass`, `Acrylic`, `CandyGlass`, `Rose`, `Lavender`, `Peach`, `Sakura`), removed the `<= 58` alpha clamp that stalled the opacity slider, balanced pastel Glass preset alphas (`~44–52%`), and synced Settings sliders whenever switching surfaces.

  * **Restored Screenshot Visibility & Top-Edge Handle (`Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`):** Re-enabled `CaptureVisibility != AlwaysVisibleInCaptures` gating in `UsesBackdropBlur` and `SyncBackdropState` so **Visible in screenshots** reliably sets `WDA_NONE` and captures the notch in screenshots without feedback blur, and added `ConfigVersion = 6` migration restoring `PillOnMaximizedWindows = true` and `TopEdgeHandle` behavior.

* **2026-12-13 — Clean 2-Module Consolidation, Surface Blending, Fillet Sync, Capture & Handle Fixes:**

  * **Cleaned Top Navigation Bar (`Rendering/NotchRenderer.cs`):** Removed unimplemented placeholder icons (`Globe`, `Bell`, `Chat`, `Folder`, `Clipboard`, `Grid`, `Sliders`, `More`, `Headphones`) so the notch cleanly shows only the 2 active modules (`Music`, `Status`) plus `Settings` (and `Lyrics` / `Palette` when applicable).

  * **Synced Concave Fillet Ears with Main Body (`Rendering/NotchRenderer.cs`):** Expanded `DrawAlbumArtBackdrop` horizontally to cover `fillet + 2px`, added `uFillet` top-keepout fade in `LiquidGlassEffect`, and replaced the asymmetric diagonal rim shader with a symmetric vertical gradient that fades out before the top ears so concave fillets never mismatch or form vertical seams.

  * **Fixed Surface Presets & Opacity Blending (`Models/NotchTheme.cs`, `Models/NotchConfig.cs`, `Rendering/NotchRenderer.cs`, `UI/SettingsWindow.xaml.cs`):** Made `GlassOpacityPercent` apply uniformly across all 7 translucent surfaces (`Glass`, `Acrylic`, `CandyGlass`, `Rose`, `Lavender`, `Peach`, `Sakura`), removed the `<= 58` alpha clamp that stalled the opacity slider, balanced pastel Glass preset alphas (`~44–52%`), and synced Settings sliders whenever switching surfaces.

  * **Restored Screenshot Visibility & Top-Edge Handle (`Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`):** Re-enabled `CaptureVisibility != AlwaysVisibleInCaptures` gating in `UsesBackdropBlur` and `SyncBackdropState` so **Visible in screenshots** reliably sets `WDA_NONE` and captures the notch in screenshots without feedback blur, and added `ConfigVersion = 6` migration restoring `PillOnMaximizedWindows = true` and `TopEdgeHandle` behavior.

* **2026-12-13 — Matched NotchPixel Curve Math (`earHandle = 0.4477`, `squircleK = 0.38`) & Card Anatomy:**

  * Updated `BuildShellPath` (`Rendering/NotchRenderer.cs`) to use true quarter-circle bezel shoulders (`f = fillet`, `earHandle = 0.4477f`) and fuller Apple continuous squircles (`s = clampedR * 1.36f`, `squircleK = 0.38f` on both Notch bottom corners and floating Island corners).

  * Updated expanded music card proportions & controls in `Rendering/NotchRenderer.cs`: bold `19.5px` track title (`_boldTypeface`), `13.5px` artist subtitle, larger `15px`-radius album art (`64–96px`), `26×26` rounded-square Palette button (`7.5px` radius + thin glass outline), double-chevron `<<` / `>>` skip icons, `21px` pause bars, and a floating white scrub time pill above the playhead when hovering/scrubbing.

* **2026-12-13 — Liquid Glass Decoupled Capture Blur, Specular Rim, & SkSL Edge Refraction:**

  * Decoupled `UsesBackdropBlur` / `SyncBackdropState` (`Models/NotchConfig.cs`, `Windowing/NotchWindow.cs`) from `AlwaysVisibleInCaptures` so `WDA_EXCLUDEFROMCAPTURE` automatically activates whenever live backdrop blur is enabled, preventing flat unblurred Glass when screenshot visibility is toggled.

  * Added `LiquidGlassEffect` SkSL (`SKRuntimeEffect`) in `Rendering/NotchRenderer.cs` (`DrawBackdropGlass`) for curved-edge optical lens refraction, subtle RGB chromatic dispersion, and Fresnel highlight along the pill perimeter, capped dark Glass tint alpha to `<= 58`, bumped backdrop vibrancy saturation to `1.58f`, and added a directional `1.5px` white specular rim + `alpha 80` outer dark hairline.

* **2026-12-13 — Audited the `Static Bloom` NotchPixel reference (not pixel-exact yet):**

  * The saved layout is about `380×157` logical px when open (`388×160` base at `98%`), versus roughly `600×225` px in the supplied reference; fixed renderer metrics cap album art at `78px` and use `15.5px` / `12.5px` title and artist fonts, so increasing only the window size would still leave proportions wrong.

  * The reference has a broad navigation row; the renderer currently implements only Music, Status, Settings, and a Palette control. Its shell uses hand-tuned Bézier factors, which approximate the curve but are not derived from measured reference geometry.

  * The saved config is `Graphite` with `CaptureVisibility=AlwaysVisibleInCaptures`; `NotchConfig.UsesBackdropBlur` disables live backdrop sampling in that capture mode. That cannot reproduce the reference's wallpaper-driven liquid glass. The settings window currently shows an unsaved Glass selection, so the displayed settings preview is not proof of the saved/runtime appearance.

* **2026-12-13 — Implemented the `Static Bloom` reference-alignment pass:**

  * Set reference-oriented defaults through config migration: open card `600×224`, radius `40`, `Glass`, Segoe UI, ambient album-art background, and `TopEdgeHandle` on fullscreen. Maximized windows no longer count as fullscreen by default, so the notch does not collapse over a maximized browser.

  * Reworked the expanded music card proportions and typography to scale with the open dimensions; added a cached blurred album-art backdrop, album-aware progress accent, and the reference's broader 11-icon navigation row while preserving existing working tab interactions.

  * Build verified with zero warnings/errors. A live pixel comparison could not be certified because the available GDI desktop capture did not reliably capture the DirectComposition overlay; treat the supplied image as a visual target for a later runtime comparison, not a claim of exact parity.

* **2026-12-13 — Matched Notch & Island Curve Geometry to NotchPixel Reference (`BuildShellPath` Squircles):**

  * Replaced circular `ArcTo` corners and concave ears in `Rendering/NotchRenderer.cs` (`BuildShellPath`) with continuous cubic Bézier curves: tight MacBook bezel concave ears (`f = fillet * 0.85`, `earHandle = 0.34`) and Apple squircle corners (`s = r * 1.38`, `squircleK = 0.50` in Notch bottom; `s = r * 1.32` on all 4 Island pill corners).

  * Removed the bright outer white rim in dark `Notch` mode (keeping only a subtle `alpha 14` inner rim when live backdrop glass is active, and `BorderColor` rim for light `PureWhite` and floating `Island` pills), and widened `filletPx` (`1.20×`) in `Windowing/NotchWindow.cs`.

* **2026-12-13 — Recovered the Windows screenshot shortcut launch path:**

  * Verified MyNotch was set to `AlwaysVisibleInCaptures` and its registered shortcuts (`Ctrl+Alt+N/H/P`) do not conflict with `Win+Shift+S`; no Windows policy disabling the shortcut was present.

  * Cleared 14 stale Snipping Tool processes and restarted Explorer. Snipping Tool reopened, and the user confirmed `Win+Shift+S` works again.

* **2026-12-13 — Smoothed Fullscreen Detection and Top-Edge Morph:**

  * Replaced the 650 ms fullscreen poll with an 80 ms check plus immediate foreground-window events; fullscreen exit now requires a brief stable clear period to prevent flicker during rapid switches.

  * Made the resting notch animate into a centered `92×5 px` top-edge handle and crossfade its surface in both directions. Separated card expansion progress from fullscreen geometry so a changing notch width is not mistaken for opening the card.

  * Fullscreen entry now collapses a pinned preview as well, keeping the selected fullscreen behavior consistent.

* **2026-12-13 — Fullscreen Top-Edge Handle Mode (`TopEdgeHandle`) & Maximized-Window Support:**

  * Added `FullscreenBehavior.TopEdgeHandle` (now default via safe `ConfigVersion = 3` migration preserving user appearance/capture settings) and `PillOnMaximizedWindows` (`true` by default) in `Models/NotchConfig.cs`, `Services/FullscreenMonitorService.cs`, and **Settings → Gaming** (`Top-edge handle` / `Floating pill` / `Normal` / `Hide` / `Game strip`), so fullscreen videos, games, AND maximized browsers/apps automatically shrink the notch into a `92×5px` top-edge accent handle (`DrawHiddenHandle`) that expands cleanly on hover (`EffectiveHiddenUntilHover` in `NotchWindow.cs`) and restores automatically on unmaximize/exit.

  * Added optional `FullscreenBehavior.FloatingPill` in `Models/NotchConfig.cs` + Gaming settings UI (`Floating pill`) so fullscreen content can morph `Notch` mode into a detached floating `Island` pill with smooth top-margin & fillet interpolation in `Windowing/NotchWindow.cs`, returning cleanly to `Notch` when exiting fullscreen.

  * Upgraded `Services/FullscreenMonitorService.cs` to check foreground `GetWindowRect` and maximized work-area bounds (`PillOnMaximizedWindows`, default `true` when `FloatingPill` is selected) directly in Step 1 (`SHQueryUserNotificationState` + bounds), walk up to `512` visible non-cloaked Z-order windows (`GetTopWindow` / `GetWindow` + `DWMWA_CLOAKED` + `WS_EX_TOOLWINDOW` + `>=35%` area threshold so small popups/PiP don't mask fullscreen), and ensure `SetFullscreenActive` calls `EnsureTopmost()`.

  * Fixed `Windowing/NotchWindow.cs` to apply `SetWindowDisplayAffinity` after `ShowWindow` and verify return status / `GetWindowDisplayAffinity` so `WDA_EXCLUDEFROMCAPTURE` properly excludes Glass / Always-hidden modes from screenshots and clean backdrop capture.

  * Updated `UI/SettingsWindow.xaml` / `.cs` so **Search settings** scans all 7 pages cleanly and **General → SCREENSHOTS, RECORDINGS & SCREEN SHARING** clearly labels **Visible in screenshots & recordings** (`Auto (Glass blur)` / `Visible in screenshots` / `Always hidden`).

  * Updated `NotchConfig.MaxLogicalHeight` to reserve `FullscreenPillTopMargin` so fixed-height `HWND` never clips expanded cards during fullscreen pill mode.

* **2026-12-13 — Added Fullscreen Mode, Slim Game Strip, Screenshot Visibility, Startup, & Global Hotkeys:**

  * Added `Services/FullscreenMonitorService.cs` (`SHQueryUserNotificationState` + monitor-scoped foreground fullscreen rect detection with `DetectEveryFullscreenApp` and `FullscreenExcludedApps`), supporting `ShowNormal`, `Hide`, and `GameStrip` (`Glass` / `NumbersOnly` background, CPU %, RAM %, mini usage bars, network `↓ Mbps`, and clock).

  * Added `CaptureVisibilityMode` (`Auto`, `AlwaysVisibleInCaptures`, `AlwaysHiddenFromCaptures`) controlling `SetWindowDisplayAffinity` (`WDA_EXCLUDEFROMCAPTURE` vs `WDA_NONE`) across all surfaces.

  * Added `Services/StartupService.cs` (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), `DefaultTabMode` (`LastUsed` / `Music` / `Status`), `ReverseMouseWheel` (`WM_MOUSEWHEEL` tab switching), tray `Hide / Show Island`, and `Services/GlobalHotkeyService.cs` (`RegisterHotKey` for `Ctrl+Alt+N`, `Ctrl+Alt+H`, `Ctrl+Alt+P`).

  * Expanded `UI/SettingsWindow.xaml` / `.cs` with **General**, **Gaming**, and **Keys** sidebar pages plus config/logs folder shortcuts.

* **2026-12-13 — Set Reset Defaults to the Requested Dimensions:**

  * Centralized the default dimensions in `Models/NotchConfig.cs` and set them to resting `196×33 px` and open `388×160 px`.

  * The settings Reset Defaults action constructs a new `NotchConfig`, so it now resets to these values; legacy migration and invalid-value fallbacks use the same baseline.

* **2026-12-12 — Verified Resting & Open Dimensions Against the NotchPixel Baseline:**

  * Confirmed the saved v2 configuration and active app use the recorded baseline: resting `240×34 px`, open `500×192 px`, with both `SizePercent` and `OpenSizePercent` at `100%`.

  * No dimension change was needed. NotchPixel's public site confirms sizing is adjustable but does not publish exact pixel defaults.

* **2026-12-12 — Fixed 2-Layer Glass Artifact & Off-Screen Black Top Capture:**

  * Removed the `7px` stepped perimeter zoom ring (`_innerCorePath` `SKClipOperation.Difference` + `Scale(1.10)` + white fill) in `Rendering/NotchRenderer.cs`, which was drawing a visible 2-layer inner frame inside the notch.

  * Fixed `Services/BackdropCaptureService.cs` reading `y1 = -24` off the top of the screen (where `BitBlt` returned `(0,0,0)` black pixels, causing a dark top bleed) by clamping capture bounds to `SM_X/Y/CX/CYVIRTUALSCREEN` and passing exact `PadLeft`/`PadTop`/`PadRight`/`PadBottom` offsets into `NotchRenderer`.

  * Updated `Windowing/NotchWindow.cs` to create the window hidden (`WS_POPUP`), apply `WDA_EXCLUDEFROMCAPTURE` and capture the clean desktop backdrop first, then show via `ShowWindow(SW_SHOWNOACTIVATE)`.

* **2026-12-12 — Liquid Glass Vibrancy, Clean Config Migration, & Milky Haze Removal:**

  * Discovered `%AppData%\MyNotch\config.json` still held legacy v1 geometry (`196×32` / `420×176`), `ProgressBarStyle: "Standard"`, `GlassOpacityPercent: 56`, and polluted read-only serialized properties. Added `[JsonIgnore]` on computed properties and `ConfigVersion = 2` one-time migration in `Models/NotchConfig.cs` + `Services/ConfigStore.cs` so old configs automatically upgrade to `240×34` / `500×192`, `Wave`, `Pixels`, `34%` Glass frost opacity, and `20 px` blur.

  * Added Apple-style `1.38×` saturation vibrancy matrix (`SKColorFilter.CreateColorMatrix`) inside `NotchRenderer.GetOrBuildBlurredBackdrop`, boosted curved rim refraction (`1.10×`, `7px`), and removed the dusty milky top sheen when live backdrop blur is active.

  * Verified `WDA_EXCLUDEFROMCAPTURE` + `BitBlt` screen sampling and sped up backdrop refresh to `66ms` (expanded) / `500ms` (collapsed).

* **2026-12-12 — Implemented True Blurred Liquid Glass & Curved Rim Refraction:**

  * Added `Services/BackdropCaptureService.cs` using reusable 32-bit DIB `BitBlt` sampling behind the notch bounds while `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` hides the notch from captures so it can see cleanly behind itself (matching NotchPixel's Glass architecture).

  * Updated `Rendering/NotchRenderer.cs` (`DrawBackdropGlass`, `GetOrBuildBlurredBackdrop`) to downscale-and-blur the sampled backdrop once per capture (`SKImageFilter.CreateBlur` on `0.5x` surface) for lag-free 144Hz animations, plus a `1.07x` scaled `6px` perimeter rim refraction pass clipped to the curved notch & concave fillets.

  * Added `GlassBlurRadius` (`6–34 px`, default `18 px`), `LiveBackdropBlur` toggle, and `48%` default Glass frost opacity in `Models/NotchConfig.cs`, `Models/NotchTheme.cs`, and `UI/SettingsWindow.xaml` / `.cs`.

* **2026-12-12 — Tuned Glass Surface to the Reference:**

  * Kept the active Glass preset and reduced its tint opacity from 68% to 56%, allowing more of the desktop to show through the notch.

  * Strengthened the clipped top specular gradient and diagonal reflection to give the translucent surface clearer highlights without drawing outside the pill mask.

  * Retained premultiplied per-pixel alpha; no full-window DWM backdrop is used, avoiding the earlier white rectangle artifact.

* **2026-12-12 — Upgraded Wave Progress Bar & Inline Lyrics Layout (Matched Reference Screenshot):**

  * Updated `ProgressBarStyle.Wave` in `Rendering/NotchRenderer.cs` to render a deep, crisp `3.8px` amplitude (`15.5px` wavelength, `2.6px` stroke) animated squiggle while playing and a gentler `1.6px` wave while paused, paired with a `2.6×13px` vertical rounded playhead pill.

  * Moved the scrubber full-width directly below the album art row with elapsed/remaining timestamps neatly underneath, and rendered synced lyrics inline below the scrubber (smoothly expanding height `+68px` via `NotchWindow.GetTargetExpandedHeight()`).

* **2026-12-12 — Matched NotchPixel Official Appearance Settings & Island Visual Design (`notchpixel.com`):**

  * Updated `Models/NotchTheme.cs` & `Models/NotchConfig.cs` to match NotchPixel's exact Surface presets (`Black`, `Graphite`, `Glass`, `Acrylic`, `Rosé`, `Lavender`, `Peach`, `Sakura`, `Candy glass`, `Pure white`), 12 Accent circle swatches (8 vibrant + 4 pastel), `SizePercent` / `OpenSizePercent` / `CornersPercent` scaling, `MotionMode` (`Fluid` / `Balanced` / `BatterySaver`), `VisualizerStyle` (`Pixels` / `Bars` / `Off`), `ProgressBarStyle` (`Wave` / `Pixels` / `Comet` / `SongShape` / `Simple`), `GlassOpacityPercent`, `FontFamily` (6 Windows fonts), and `ShowSongTitleInClosedPill`.

  * Redesigned `Rendering/NotchRenderer.cs` to match NotchPixel's card anatomy: centered monochrome icon top bar with glowing active square dot, top-right circular Palette toggle (`Album colours` vs `Plain`), `84×84` album art with overlapping corner badge, right-aligned minimalist transport controls, remaining time (`-m:ss`), and 5 progress bar styles (including Rosé hearts & Lavender sparkles).

  * Rebuilt `UI/SettingsWindow.xaml` / `.cs` after `appearance.mp4`: adaptive surface-themed window with `Search settings`, icon sidebar with right-edge accent dot, top gradient wallpaper **Live Preview Card** with `Resting | Open` segmented pill, segmented pill controls, 2-row Surface pills, 12 circular Accent swatches, and `Island` / `Music & Rules` / `Dimensions` pages.

  * Added legacy enum name migration in `Services/ConfigStore.cs` so existing saved configs upgrade cleanly without resetting user preferences.

* **2026-12-12 — Removed Rectangular Acrylic Backdrop Artifact:**

  * Root cause: `DWMWA_SYSTEMBACKDROP_TYPE=DWMSBT_TRANSIENTWINDOW` painted Desktop Acrylic across the full expanded `HWND` bounds, bypassing the notch-shaped window region and creating the large white rectangle behind the pill.

  * Removed the system backdrop. The overlay now relies on its premultiplied per-pixel alpha and notch-shaped region, keeping translucent pixels inside the rendered pill only. Rebuilt successfully with zero warnings/errors.

* **2026-12-12 — Theme-Aware Accent & Typography Polish:**

  * Added a shared typography scale for the Skia overlay and Settings; aligned Settings font sizing to the existing Segoe UI hierarchy.

  * Replaced fixed blue Settings focus, selection, and primary-button colors with live theme accent brushes, including hover/pressed shades, subtle selection tint, and contrast-aware foregrounds. Dynamic resources safely refresh frozen WPF brushes as themes change.

  * Refined built-in accent colors for Liquid Glass, Pure Black, Obsidian, and Acrylic. The overlay play/pause button now uses contrast-aware glyph color and visibly subdued disabled styling.

  * Kept the Settings font family as a literal because WPF cannot convert the shared string constant to `FontFamily` in XAML. Built cleanly (zero warnings/errors), relaunched MyNotch, and confirmed the Settings window opened without runtime errors.

* **2026-12-12 — Reference Progress Bar & Translucent Glass Surface:**

  * Changed the music progress indicator default to a slim 2.25 px linear track with a persistent theme-accent position dot; retained Wavy and Glow as optional styles.

  * Reduced Liquid Glass, Acrylic, and Graphite surface opacity. The active Graphite config now uses `#C61E2026` (78% opacity) and Standard progress.

  * Built cleanly with zero warnings/errors and launched the updated app. The surface uses premultiplied per-pixel alpha to keep the notch translucent without drawing outside its shape.

* **2026-12-12 — Fixed Concave Fillet Seam (`DrawSurfaceOverlays`):**

  * Fixed `DrawSurfaceOverlays` in `Rendering/NotchRenderer.cs` calling `canvas.DrawRect(rect, _shaderPaint)` instead of `canvas.DrawPath(_pillPath, _shaderPaint)` for the Liquid Glass sheen and ambient album-art radial glow, which had left the outer concave ears dark/unlit with a vertical seam against the main body.

* **2026-12-12 — Fixed Anti-Aliased Radius & Concave Edge Polish:**

  * **Root cause:** `NotchWindow.UpdateInputRegion` clamped `SetWindowRgn` tightly to the exact integer pixel boundary of the pill, causing GDI's 1-bit aliased region to chop off Skia's anti-aliased bottom corner arcs and concave fillet strokes. Additionally, `NotchRenderer` closed the border path across `y = 0` in `Notch` mode and layered muddy dark strokes over the curved edges.

  * **Fixes:** Expanded `SetWindowRgn` outward by `2px` (`aaPad`) so Skia's anti-aliased curves render cleanly through DirectComposition without GDI clipping while keeping outer margins click-through; drew an open-top border path in `Notch` mode so the rim flows smoothly out of the top screen bezel without a horizontal top seam; removed thick inner corner strokes; and increased expanded top bar padding slightly.

* **2026-12-12 — Fixed & Redesigned `SettingsWindow` UI:**

  * Replaced default light Aero `ComboBox` / `ComboBoxItem` / `ScrollBar` / `TextBox` templates in `UI/SettingsWindow.xaml` with custom dark-themed `ControlTemplate`s so dropdown text and popups have crisp high-contrast `#F0F2F7` text on `#111318`/`#171920` dark surfaces.

  * Fixed header `Pin Expanded Preview` clipping by switching from `DockPanel` to a `*, Auto` `Grid` with wrapping subtitle text.

  * Reorganized settings into a clean left sidebar (`Appearance`, `Monitor & Position`, `Resting & Hover`, `Music & Lyrics`, `Dimensions`) and enabled Windows 11/10 dark title bar via `DwmSetWindowAttribute` (`DWMWA_USE_IMMUTABLE_DARK_MODE`).

* **2026-12-12 — Implemented Visual Polish Pass (#1) & Resting Pill Faces / Placement (#2):**

  * Added `Models/NotchTheme.cs` (10 curated presets with light/dark sheen detection), `Models/SystemStatus.cs`, `Services/MonitorService.cs` (multi-monitor bounds), `Services/SystemStatusService.cs` (on-demand CPU/battery/clock sampler), and `Services/LyricsService.cs` (on-demand LRCLIB LRC fetcher & parser).

  * Upgraded `Services/MediaService.cs` with dominant album-art `AmbientColor` extraction and `UpdateMusicFilter(...)` supporting per-app `ExcludeApps` / `OnlyListedApps` with automatic multi-session fallback.

  * Upgraded `Rendering/NotchRenderer.cs` with concave MacBook notch fillets, Liquid Glass top-to-bottom specular sheen, ambient album glow, top navigation tabs (`Music`, `Status`, `Lyrics`, `Theme`, `Settings`), resting faces (`ClockDate`, `Clock`, `Battery`, `Cpu`, `Brand`, `MinimalDot`, `HiddenUntilHover`), 30fps `RoundedBars` / `PixelDots` visualizers, `Wavy` / `Standard` / `Glow` progress bars, and synced lyrics view.

  * Updated `Windowing/NotchWindow.cs` with exact concave-ear `SetWindowRgn` cutouts, configurable `OpenDelayMs` hover timer, `Left`/`Center`/`Right` + multi-monitor positioning, and hit-testing for all tabs and utility buttons.

  * Expanded `UI/SettingsWindow.xaml` / `.cs` with live controls for concave fillets, monitor selector, screen placement, resting faces, open/collapse delays, visualizer & progress bar styles, ambient glow, synced lyrics, app filter rules, and theme preset selector.

* **2026-12-12 — Analyzed `notchpixel.com` Reference Design & Full Feature Blueprint:**

  * Inspected `notchpixel.com` (homepage, 18 Tour tabs, `/footprint`, `/updates`, `/press`, `/features/*`, `/guides/`) via browser analysis and online search.

  * Documented NotchPixel's visual anatomy (concave upper notch fillets, Liquid Glass/Acrylic/Pure Black/Soft themes, top icon tab bar, resting faces, 30fps equalizer dot/bar styles, album-art ambient tint, ClearType crispness, and \~13 MB / 0% idle CPU target) and full 13-module roadmap in Section 4.

  * Added explicit rule to automatically update `idea.md` after every task.

* **2026-12-12 — Core Reliability Audit Fixes:**

  * Replaced margin `HTTRANSPARENT` hit testing with a rounded window region that tracks the pill geometry, including square top corners in Notch mode. The region makes outside input pass through across process boundaries; it clips the external shadow, so the renderer now uses inset edge strokes.

  * Added DPI-change handling that applies the OS suggested position and scales the surface, uses primary monitor bounds for placement, and repositions after display topology changes. Monitor selection remains primary-display based.

  * Media controls now honor SMTC capability flags for visual and input states. Serialized current-session access, discarded stale thumbnail results, avoided disposing the refresh semaphore during in-flight operations, and logged media command failures.

  * Added config normalization and atomic JSON replacement, logged malformed config, guarded native window procedures, and pinned direct NuGet versions with a generated lock file.

  * Initialized Git with a `.gitignore` for build output. Build verified successfully with zero warnings/errors using a separate output folder; live click-through, DPI, and performance still need runtime verification.

* **2026-12-12 — Initial Scaffold & Settings UI:**

  * Installed `.NET SDK 10.0.405` via `winget`.

  * Created base `MyNotch` project, D3D11/DirectComposition/SkiaSharp renderer, Win32 click-through `NotchWindow`, `TrayIcon`, `ConfigStore`, and WPF `SettingsWindow`.

* **2026-12-12 — Fixed Right-Click Crash, Eliminated Lag, Added `idea.md`:**

  * **Root cause of right-click crash:** During `SettingsWindow.InitializeComponent()`, setting `Minimum` on XAML `Slider` controls coerced `Value` and fired `SliderValueChanged` -> `PushLiveConfig()` while `_isLoadingUi` was still `false` and `_workingConfig` / later controls were not yet ready (`NullReferenceException` inside `WndProc`, terminating `MyNotch.exe`). Fixed by setting `_isLoadingUi = true` before `InitializeComponent()`, guarding `PushLiveConfig()` with `if (_isLoadingUi || !IsLoaded) return;`, marshaling `OpenSettings` / `ToggleMode` / `ExitApp` via `Dispatcher.BeginInvoke`, and adding `DispatcherUnhandledException` handling in `App.xaml.cs`.

  * **Root cause of lag:** `NotchRenderer` was running an expensive CPU Gaussian blur (`SKImageFilter.CreateDropShadow(0, 4, 10, 10, ...)`) and allocating `SKPaint`/`SKFont`/`SKTypeface`/`SKPath` on every frame, combined with low-resolution `WM_TIMER` (`16ms`) + blocking `_swapChain.Present(1, ...)`. Replaced with a fast 3-layer vector soft shadow + cached Skia objects + `Present(0, PresentFlags.None)`, and moved animation to DWM-synced `CompositionTarget.Rendering` with `Stopwatch` `dt`-based smoothing (still detaches when idle for `0%` CPU).

* **2026-12-12 — Added Now Playing Media Controls:**

  * Added `Models/MediaState.cs` and `Services/MediaService.cs` using WinRT `GlobalSystemMediaTransportControlsSessionManager` (event-driven session/media/playback/timeline listeners + `128x128` downscaled `SKImage` album art caching).

  * Updated `Rendering/NotchRenderer.cs` with compact collapsed Now Playing view (mini art, truncated title, equalizer bars) and expanded Now Playing UI (rounded album art, title/artist/source badge, elapsed/duration timestamps, scrubbable progress bar, Previous/Play-Pause/Next buttons with hover/press states).

  * Updated `Windowing/NotchWindow.cs` and `App.xaml.cs` with click/scrub hit-testing (`WM_LBUTTONDOWN` / `WM_LBUTTONUP` / `SetCapture`) and an on-demand `250ms` progress timer that runs only while expanded and playing (`0%` idle CPU otherwise).

# 2026-12-13 — Smoothed the WinForms Island Outline

* Removed the hard GDI+ silhouette clip from the main island frame. The full card now renders before a fine-flattened Skia alpha mask is applied, giving its outline and corner antialiasing a shared, smooth edge.

* Kept the collapsed idle hover target by painting its low-alpha hit area after the silhouette mask.

* Build verified successfully (0 errors; 6 existing unused-field warnings).

## 2026-12-13 — Matched Glass Surface and Fullscreen Edge

* Removed the adaptive dark scrim from the island's Liquid Glass and stopped using the custom animated ribbed album-art treatment; the surface now relies on the live blurred backdrop and its subtle tint.

* Slim idle and fullscreen strips now use a straight roof edge with smoothly rounded lower corners, avoiding a pinched contour at the screen boundary.

## 2026-12-13 — Settings Window Recovery

* Added a process-wide mutex so launching MyNotch twice cannot create overlapping island and Settings windows.

* Settings render exceptions and layered-window presentation failures now write throttled diagnostics to the existing MyNotch log instead of being silently swallowed.

* Set a dark native form fallback so a delayed first custom frame no longer flashes a white rectangle.

## 2026-12-13 — Returned to the Original WPF App

* Stopped the Windows port and built the original root WPF source separately, excluding `MyNotchWindows/` from its compilation.

* Launched the original app from `bin/OriginalWpf/net10.0-windows10.0.19041.0/MyNotch.exe` (PID 31080).

## 2026-12-13 — Fixed Thin-Handle Glass Radius Crash

* The fullscreen top-edge handle's 5.5 px height made its valid optical corner radius smaller than the shader's hardcoded 4 px minimum, throwing on each render frame. The radius now clamps from zero to half the actual smaller dimension.

* Original WPF build succeeds with 0 warnings and 0 errors.

## 2026-12-15 — Fixed Win+Shift+S Hotkey Passthrough, Live Notification Text Syncing & Color Emojis

* **Native `Win+Shift+S` Snipping Shortcut (`Services/QuickControlsService.cs`, `App.xaml.cs`):** Stopped swallowing `Win+Shift+S` (`return (nint)1`) inside `OnLowLevelKeyboard` and removed the duplicate `TriggerSnip()` launch on `SnippingShortcutDetected` so Windows handles `Win+Shift+S` natively while MyNotch still triggers temporary screenshot click-through visibility.

* **Reliable Notification Text Extraction & Sync (`Services/NotificationReminderService.cs`):**

  * Added queued re-syncing (`_pendingResync`, `_pendingBannerTrigger`) so rapid notification bursts never get dropped while a sync is in flight, kept lightweight 1.0s polling active alongside event subscriptions, and tracked `(Title, Body, TimestampTicks)` snapshots (`_seenNotificationSnapshots`) so in-place toast updates (such as WhatsApp messages) refresh both the feed/banner and re-trigger banners cleanly.

  * Added binding fallback (`ToastGeneric` -> first available binding) and `NormalizeNotificationLine(...)` to cleanly collapse multiline bodies (`" · "`) while preserving variation selectors and ZWJ emoji clusters.

* **Skia Color Emoji & Unicode Fallback (`Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`):** Added `DrawTextWithFallback`, `MeasureTextWithFallback`, and grapheme-cluster-safe `FitTextWithEllipsis` using `Segoe UI Emoji` and `SKFontManager.Default.MatchCharacter(...)` so notification titles/bodies, alert banners, reminders, music metadata, lyrics, and clipboard cards render emojis without broken surrogates or tofu boxes.

* **Verification:** Rebuilt `MyNotch.csproj` (`0 Warning(s), 0 Error(s)`) and ran `RenderVerify` (`NormalizeNotifLineTest`, `notif_icons_test.png` visually inspected).

* **2026-12-15 (Follow-up) — Notification Typography Weight, Size & Anti-Aliasing Fix (`Rendering/NotchRenderer.cs`):**

  * Enabled subpixel positioning with smooth vector anti-aliasing (`SKFontEdging.Antialias`, `Subpixel = true`, `SKFontHinting.None`) across UI and fallback `SKFont` instances via `CreateUiFont`, eliminating thin, jagged integer-hinted glyph stems and uneven kerning on `1.0x` DPI displays.

  * Matched official NotchPixel notification card readability by introducing `_mediumTypeface` (`SKFontStyleWeight.Medium`), `_notifTitleFont` (`13.0f` SemiBold), and `_notifBodyFont` (`11.8f` Medium), and raising notification body/timestamp/footer contrast (`subA = 222`, footer count `215`) across `DrawNotificationsTab`, `DrawNotificationRowText`, and `DrawAlertBanner`.

  * Rebuilt (`0 Warning(s), 0 Error(s)`) and visually verified `notif_icons_test.png` side-by-side against official NotchPixel `notifications.webp`.

* **2026-12-15 (Follow-up 2) — Snipping Tool Zombie Deadlock & Screenshot Click-Through Grace Fix (`Windowing/NotchWindow.cs`, `Services/LauncherCaptureService.cs`):**

  * Diagnosed why `Win+Shift+S` still failed on the live system even after native passthrough was restored: 20 deadlocked `SnippingTool.exe` instances (dating back to earlier hung sessions) remained suspended in background holding `SnippingTool`'s single-instance activation pipe, causing new `ms-screenclip:///?source=HotKey` launches from `explorer.exe` to stall as 3-thread stubs.

  * Cleared the hung `SnippingTool.exe` instances, added stale redirect-stub cleanup (`MainWindowHandle == 0`, `Threads.Count <= 4`, age `> 4s`) inside `LauncherCaptureService.TriggerSnip()`, and extended `NotchWindow.ActivateTemporaryScreenshotVisibility` click-through grace (`_tempScreenshotClickThroughGraceTicks`) from `320ms` to `750ms` so the notch stays click-through while Snipping Tool initializes.

  * Rebuilt (`0 Warning(s), 0 Error(s)`), relaunched `MyNotch.exe` (`PID 43636`), and verified `ms-screenclip:` immediately opens a live Snipping Tool overlay window while `MyNotch` is running.

## 2026-12-15 — NotchPixel Widgets 2×2 Redesign, Real Location/World Clock, Focus Ring & PC Stats Sparklines

* **Removed Fake `"Tokyo"` Default & Hardcoded Focus+RAM Coupling (`Models/NotchConfig.cs`, `Services/ConfigStore.cs`):**

  * Bumped `CurrentConfigVersion = 12`, added `WidgetKind` (`Clock, Calendar, Weather, Todo, Focus, Battery, PcStats`) + 4-slot `WidgetSlots`, `WorldClockTimeZoneId`, `WorldClockPresets`, and `FocusBreakMinutes`.

  * Migrated legacy configs (`ConfigVersion < 12`) to clear the untouched `"Tokyo"` default so the Clock card displays real local date & timezone (`ddd, MMM d · UTC+...`) unless a World Clock city is explicitly chosen.

* **Real Local Weather, H/L Forecast & Direct Enable/Refresh (`Models/SystemStatus.cs`, `Services/LocalWeatherService.cs`):**

  * Updated Open-Meteo query for daily `temperature_2m_max` / `temperature_2m_min` (`H / L`), checked `Geolocator.RequestAccessAsync()` automatically on tab open if already granted, and exposed a direct `"Enable location"` / refresh CTA inside the Weather card when location is off.

* **Live PC Stats Telemetry + Focus Timer Presets (`Services/SystemStatusService.cs`, `Services/FocusTimerService.cs`):**

  * Added 24-point CPU, RAM, and optional NVIDIA NVML GPU/temperature history ring buffers + network throughput only while active (`0%` idle CPU), and added `FocusTimerService.CyclePreset()` (`25 + 5` / `50 + 10` / `75 + 5 min`).

* **NotchPixel-Accurate 2×2 Widgets Renderer & Settings UI (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, `App.xaml.cs`, `UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`):**

  * Rebuilt `DrawStatusTab` to render all 7 widgets cleanly across 4 configurable slots with inner-corner clearance around the floating center Reminders Bell (and inserted `TabNotifications` at hit index `0` of `statusHits` so bell clicks always win over underlying cards).

  * Added Settings UI under **WIDGETS & WORLD CLOCK** (`Top-left`, `Top-right`, `Bottom-left`, `Bottom-right` slot pickers, 1-click `Classic` and `Calendar · Focus · Weather · PC Stats` presets, and World Clock city selector).

  * Rebuilt (`0 Warning(s), 0 Error(s)`) and verified via `RenderVerify` (`WidgetMigrateTest`, `SystemStatsTest`, `WidgetsBellHitFirst=True`, `widgets_classic_test.png`, and `widgets_focus_stats_test.png`).

* **2026-12-15 (Follow-up 3) — Coding Agents (`>_`), Browser Media Thumbnail Fix & Camera LED Diagnosis:**

  * **Camera Blink Answer & Fix:** Confirmed `CallsPrivacyService` never opens the webcam stream during normal startup/idle; the brief webcam LED blink happened only because `RenderVerify` invoked `ToggleCameraPreview()` during its build test pass. Gated that hardware probe behind `--probe-camera` in `RenderVerify/Program.cs`.

  * **Browser Media Artwork Fix (`Services/MediaService.cs`, `Rendering/NotchRenderer.cs`):**

    * Stopped locking out thumbnail updates by `(source, title, artist, album)` when Chromium pushes a delayed `MediaPropertiesChanged` thumbnail update; added SHA-256 thumbnail signature comparison (`_lastThumbSig`).

    * Added `IsLikelyBrowserAppIcon` (rejects transparent-corner app icons like Brave's lion logo or Chrome's disc), `CropYouTubeLetterboxIfNeeded` (`480x360` black-bar letterbox crop to `270x270`), a 600ms SMTC retry + non-blocking iTunes Search API artwork fallback with 24-entry LRU disposal cache (`MaxArtCacheEntries = 24`), scaled null-art `♪` placeholder, and legibility scrim over ambient album-art text.

  * **Coding Agents (`>_`) Alignment (`Models/NotchFeatureModels.cs`, `Services/AgentsLoopbackService.cs`, `Rendering/NotchRenderer.Modules.cs`, `Windowing/NotchWindow.cs`, `App.xaml.cs`):**

    * Added clickable status filter pills (`Needs you`, `Working`, `Done`), `FileSystemWatcher` on `%AppData%\MyNotch\agent-events.jsonl`, window-title repo extraction + `FocusAgent(id)` window activation, per-item `DismissAgent` (`×` on `Done`), brand squircles (Claude coral starburst `✳`, Codex `>_`, Antigravity sparkles, Cursor/Code), animated `Working` progress arc (only while Agents tab is active), vector status badges (`!` / `✓`), empty-state `"Copy hook"` action, and mouse-wheel scrolling.

  * Rebuilt (`0 Warning(s), 0 Error(s)`), ran `RenderVerify` (`MediaArtTest: BrowserLogoRejected=True OpaquePhotoAccepted=True YtLetterboxCropped=270x270`, zero camera LED blink), visually inspected `agents_tab_test.png` & `media_browser_art_test.png`, and relaunched `MyNotch.exe`.

* **2026-12-15 (Follow-up 4) — Live Coding Agents (`>_`) Accuracy & Codex Hook Parsing Fix (`Services/AgentsLoopbackService.cs`, `App.xaml.cs`):**

  * Diagnosed both causes of perpetual false `"Working"` cards: (1) `RefreshLocalAgents` unconditionally tagged any idle `codex` / `claude` / `Antigravity` / `Cursor` background process as `AgentRunStatus.Working`, and (2) `ApplyAgentJsonLine` did not parse standard Codex/Claude hook payloads (`hook_event_name`, `session_id`, `cwd`, `tool_name`, `?source=codex` from `~/.codex/hooks.json`), falling back to `"Coding Agent · Working... · workspace"` even on `Stop` events.

  * Replaced blind process guessing with live session log inspection for Codex (`task_started` / `task_complete` / `turn_aborted`), Claude Code (`stop_reason`), and Antigravity (`transcript.jsonl` `PLANNER_RESPONSE` + write recency), unified `codex:{session_id}` IDs with hook payloads, added proper `Stop` / `SessionEnd` / `Interrupt` / `PermissionRequest` / `PreToolUse` / `PostToolUse` / `UserPromptSubmit` mapping, ignored empty `{}` / `GET /agent` probes, added `SetAgentsTabVisible` 2.5s auto-refresh while open, stale-working pruning, and `_dismissedVersions` tracking so cleared `Done` turns stay dismissed.

  * Built (`0 Warning(s), 0 Error(s)`) and verified via `RenderVerify` (`AgentsCheck: EmptyNull=True Stop=codex:abc-123/Done Perm=NeedsYou Tool=Running Bash CodexTaskComplete=Done`, zero camera LED probe).

* **2026-12-15 (Follow-up 5) — Clipboard & Shelf Image Thumbnail Fix (`Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`, `Services/ClipboardHistoryService.cs`, `Services/FileShelfService.cs`):**

  * Fixed the `_imagePaint.Color` alpha leak: `DrawArtworkOrPlaceholder` mutated `_imagePaint.Color` without resetting to `SKColors.White` (leaving alpha at `0` when collapsed music art faded out), while `DrawClipboardTab` and `DrawBanner` called `DrawImage(..., _imagePaint)` without setting `_imagePaint.Color`, causing Clipboard image thumbnails to draw completely invisible (`160 × 107` label over empty dark box). Also reset `_imagePaint.Color` after `DrawCallsTab` camera rendering.

  * Added shared aspect-fill `DrawCoverImage` crop helper for both Clipboard image cards and Shelf photo frames, added bottom dark contrast scrims behind Clipboard image dimension labels (displaying original dimensions from `item.Title`), handled missing-thumbnail image fallback cleanly, upgraded thumbnail decoding via `SKSurface` (`220px` Clipboard / `128px` Shelf) with `RepairZeroAlphaIfOpaqueRgb` for `Bgr32` sources and direct `"PNG"` clipboard stream support.

  * Verified with `dotnet build` (`0 Warning(s), 0 Error(s)`) and `RenderVerify` (`ClipboardImageTest: Orig=434x290 Thumb=220x147`).

* **2026-12-15 (Follow-up 4) — Live Coding Agents (`>_`) Accuracy & Codex Hook Parsing Fix (`Services/AgentsLoopbackService.cs`, `App.xaml.cs`):**

  * Diagnosed both causes of perpetual false `"Working"` cards: (1) `RefreshLocalAgents` unconditionally tagged any idle `codex` / `claude` / `Antigravity` / `Cursor` background process as `AgentRunStatus.Working`, and (2) `ApplyAgentJsonLine` did not parse standard Codex/Claude hook payloads (`hook_event_name`, `session_id`, `cwd`, `tool_name`, `?source=codex` from `~/.codex/hooks.json`), falling back to `"Coding Agent · Working... · workspace"` even on `Stop` events.

  * Replaced blind process guessing with live session log inspection for Codex (`task_started` / `task_complete` / `turn_aborted`), Claude Code (`stop_reason`), and Antigravity (`transcript.jsonl` `PLANNER_RESPONSE` + write recency), unified `codex:{session_id}` IDs with hook payloads, added proper `Stop` / `SessionEnd` / `Interrupt` / `PermissionRequest` / `PreToolUse` / `PostToolUse` / `UserPromptSubmit` mapping, ignored empty `{}` / `GET /agent` probes, added `SetAgentsTabVisible` 2.5s auto-refresh while open, stale-working pruning, and `_dismissedVersions` tracking so cleared `Done` turns stay dismissed.

  * Built (`0 Warning(s), 0 Error(s)`) and verified via `RenderVerify` (`AgentsCheck: EmptyNull=True Stop=codex:abc-123/Done Perm=NeedsYou Tool=Running Bash CodexTaskComplete=Done`, zero camera LED probe).

* **2026-12-15 (Follow-up 5) — Clipboard & Shelf Image Thumbnail Fix (`Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`, `Services/ClipboardHistoryService.cs`, `Services/FileShelfService.cs`):**

  * Fixed the `_imagePaint.Color` alpha leak: `DrawArtworkOrPlaceholder` mutated `_imagePaint.Color` without resetting to `SKColors.White` (leaving alpha at `0` when collapsed music art faded out), while `DrawClipboardTab` and `DrawBanner` called `DrawImage(..., _imagePaint)` without setting `_imagePaint.Color`, causing Clipboard image thumbnails to draw completely invisible (`160 × 107` label over empty dark box). Also reset `_imagePaint.Color` after `DrawCallsTab` camera rendering.

  * Added shared aspect-fill `DrawCoverImage` crop helper for both Clipboard image cards and Shelf photo frames, added bottom dark contrast scrims behind Clipboard image dimension labels (displaying original dimensions from `item.Title`), handled missing-thumbnail image fallback cleanly, upgraded thumbnail decoding via `SKSurface` (`220px` Clipboard / `128px` Shelf) with `RepairZeroAlphaIfOpaqueRgb` for `Bgr32` sources and direct `"PNG"` clipboard stream support.

  * Verified with `dotnet build` (`0 Warning(s), 0 Error(s)`) and `RenderVerify` (`ClipboardImageTest: Orig=434x290 Thumb=220x147`).

* **2026-12-15 (Follow-up 6) — Nothing Design System Mobile Web UI (`Services/PcDeckService.cs`, `Services/FileShelfService.cs`):**

  * Redesigned the mobile web surfaces served to phones (**PC Deck PWA**, manual PIN pairing, approval screen, PWA home-screen icon, and **Shelf Wi-Fi File Transfer** page) using the **Nothing OS 3.0 industrial design system**: pure OLED `#000000` canvas with subtle `14px` optical dot-matrix grid, matte `#121214` / `#1C1C20` hairline hardware cards (`rgba(255,255,255,.11)`), intentional Nothing Red (`#D71921`) focal status indicators (live/recording dot, CPU load bar, pinned tag dot, upload progress, center touch-pad pulse), tabular monospace labels (`DECK // OS`, `01 FROM PC`, `02 TO PC`, `03 TEXT TO PC`), Nothing Paper White light theme (`#F4F4F2`), custom range sliders, and monochrome `1.75px` stroke inline SVG icons replacing all emojis—while preserving all routes, tokens, DOM IDs, and WebSocket/HTTP functionality unchanged.

  * Built (`0 Warning(s), 0 Error(s)`) and passed full `RenderVerify` (`ShelfHttpChecks`, `PcDeckAuthWS`, and all rendering/service checks, zero camera probe).

* **2026-12-15 (Follow-up 7) — Nothing OS Mobile Polish Pass (`Services/PcDeckService.cs`, `Services/FileShelfService.cs`):**

  * **PC Deck Mobile Polish (`BuildPwaHtml`):** Enabled true frosted surface backdrop blur (`backdrop-filter: blur(22px)`) for `look-frosted` mode while keeping `look-dark` solid OLED matte; added live header clock (`HH:mm // DECK`), `PLAYING` equalizer badge on cover art + concentric dotted vinyl SVG when idle, live filled-track progress (`--pct`) on seek and volume sliders, discrete 10-segment dot-matrix gauges (`pCpuDots`, `pRamDots`, `pBatDots`) with Nothing Red threshold & green charging states, and seamless monogram fallback when an app icon fails to load (`im.replaceWith(fb)`).

  * **Shelf Wi-Fi Polish (`BuildPhoneTransferHtml`):** Added live ready-file counter (`01 FROM PC (<N>)`), bordered monospace file-extension pills, and instant `Copied ✓` / `Copied to PC ✓` button micro-feedback.

  * Built (`0 Warning(s), 0 Error(s)`), passed all `RenderVerify` checks (`PcDeckAuthWS`, `ShelfHttpChecks`, `ClipboardImageTest`, zero camera probe), and relaunched `MyNotch.exe`.

* **2026-12-15 (Follow-up 8) — Connect Device & Pairing Flow Refinement (`Services/PcDeckService.cs`):**

  * Upgraded `BuildWaitingOrScanHtml` with a `PHONE ••●•• PC NOTCH` link diagram, 6 individual `3 · 3` hardware-keycap PIN cells (`pinCells` backed seamlessly by `#codeInp` for autofill, paste, and backspace) with live `0 / 6` counter and `#D71921` active slot border, labeled optional device name field, inline validation row, and primary `"Connect device"` pill.

  * Upgraded `BuildPairingHtml` with a top spaced PIN badge, Phone-to-PC dot-matrix bridge card (`[Phone] ⋮⋮⋮ [PC]`), and a `"Try another code"` recovery button when expired or declined.

  * Verified with `dotnet build` (`0 Warning(s), 0 Error(s)`), full `RenderVerify` (`exit code 0`), and live `MyNotch.exe` relaunch.

* **2026-12-15 (Follow-up 9) — Save Device Persistence & One-Click Reconnect (`Models/NotchFeatureModels.cs`, `Services/PcDeckService.cs`, `Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`, `Windowing/NotchWindow.cs`, `App.xaml.cs`):**

  * Added explicit `Allow & save` vs `Once` (session-only, with an inline `Save` button on unsaved live rows) and per-device `×` remove (`RevokeDevice`) on every device row—visible both when PC Deck is Off and On.

  * Updated `PcDeckService.Start()` so clicking **Turn on** when saved phones exist (`_devices.Any(d => d.IsSaved)`) skips the QR/code screen (`_showQr = false`) and opens ready for phone-page refresh; when all saved phones are removed, **Turn on** returns to the QR/PIN flow cleanly.

  * Added `GET /auth-check` and `clearSavedToken` handling in `BuildWaitingOrScanHtml` / `BuildPwaHtml`: turning Deck off preserves the phone's `localStorage` token (`Offline · Refresh when On` + automatic retry), while removing a saved device (`403`) clears the stale token and returns the phone straight to pairing with zero redirect loop.

  * Built (`0 Warning(s), 0 Error(s)`) and verified via `RenderVerify` (`PcDeckSaveTest: SavedSkipsQr=True SavedAuth=200 RevokedAuth=403 ClearsStaleTok=True RevokedShowsQrAgain=True`).

* **2026-12-15 (Follow-up 10) — Nothing-Style Mobile Disconnected State (`Services/PcDeckService.cs`):**

  * Updated `BuildPwaHtml` so when PC Deck is turned off (`Stop()` / WebSocket disconnect), `showDisconnectedState()` activates `body.is-disconnected`: hiding the disabled controls/dock and blurred cover backdrop, and displaying a centered `#offlinePanel` Nothing OS card (`DISCONNECTED // LINK OFF`, broken `[Phone] ··✕·· [PC]` hardware bridge, `<PC> is off` heading, **Reconnect now** and **Forget this PC** pills) while quietly polling every 1.8s so turning Deck back On restores the live UI automatically (and HTTP `403` when removed clears the token and returns to pairing).

  * Built (`0 Warning(s), 0 Error(s)`), passed all `RenderVerify` checks (`exit code 0`, zero camera probe), and relaunched `MyNotch.exe`.

* **2026-12-15 (Follow-up 11) — Refined Collapsed CPU Pill (`Rendering/NotchRenderer.cs`):**

  * Removed the fluctuating center progress bar in `RestingFace.Cpu` while keeping `CPU` on the left and the percentage readout (`6%`) on the right in their exact positions; replaced the plain circle with a vector microchip die glyph (with subtle halo and load-based color threshold at `60%` amber / `85%` red) and crisp `_smallMediumFont` `CPU` typography. Made no other changes.

  * Built (`0 Warning(s), 0 Error(s)`), verified via `RenderVerify` (`exit code 0`, `resting_cpu_test.png`), and relaunched `MyNotch.exe`.

* **2026-12-15 (Follow-up 12) — Rosé Theme Refinement, Beta Settings UI, First-Run Onboarding, Cleanup & Hardened Release EXE:**

  * **Rosé Theme (`Models/NotchTheme.cs`, `Rendering/NotchRenderer.cs`):** Refined ONLY `NotchThemePreset.Rose` (leaving all other themes untouched) to a wine-plum translucent fill (`#D8341624`) with soft pink rim catchlight (`#54F9A8D4`), drifting floating mini rose hearts inside `DrawAmbience`, floating micro-hearts above the timeline, and a glowing white heart playhead inside `DrawHeartProgressBar`.

  * **Settings & Onboarding (`UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`, `UI/OnboardingWindow.xaml`, `UI/OnboardingWindow.xaml.cs`, `Models/NotchConfig.cs`, `Services/ConfigStore.cs`, `App.xaml.cs`):** Updated version badge to `"Beta"`, replaced `"NotchPixel"` references with `"MyNotch"` + pixel-M logo mark, upgraded all `CheckBox` toggles to sleek pill `ToggleSwitch` controls, added `Setup & Permissions Wizard…` (`HasCompletedOnboarding` for fresh installs + Settings button) guiding first-time users through Notification Access, Location for Weather, Private Wi-Fi/Firewall, and Startup.

  * **Cleanup & Hardened Release EXE (`MyNotch.csproj`, `Services/RuntimeShield.cs`, `Services/TaskbarAppService.cs`, `obfuscar.xml`):** Removed unused `artifacts/` (\~1.8 GB) and `MyNotchWindows/` (\~8.6 MB) folders; replaced `Assembly.Location` (`IL3000`) with `AppContext.BaseDirectory`; added `#if !DEBUG` `RuntimeShield` anti-debug / anti-profiler / anti-startup-hook guards; published compressed ReadyToRun single-file `c:\mynotch\dist\MyNotch.exe` obfuscated via Obfuscar (`HideStrings=true`, symbol renaming excluding WPF XAML/Models) with symbols stripped (`DebugType=none`, no `idea.md` or `.pdb`).

## 2026-12-16 — Unified PC Deck File Shelf PWA, GitHub Auto-Update System, Acrylic/Glass Polish, Notifications & Bluetooth/Lyrics/Ambient Upgrades

* **Unified File Shelf in PC Deck + Installable PWA (`Services/PcDeckService.cs`, `App.xaml.cs`):** Integrated the File Shelf transfer flow directly inside the PC Deck localhost server as an installable mobile PWA.

* **GitHub Auto-Update System (`Services/UpdateService.cs`, `Services/AppRegistrationService.cs`, `MyNotch.csproj`, `UI/SettingsWindow.xaml(.cs)`, `App.xaml.cs`):** Wired version `1.0.0` updates to the public releases-only repository `Goatissues/MyNotch` (`MyNotch.zip` + `MyNotch.exe.sha256` verification + in-app update check/install flow).

* **Acrylic Micro-Grain & Glass Blur Slider Fix (`Rendering/NotchRenderer.cs`):**

  * Fixed SkiaSharp `SKBitmap.SetPixel` double-premultiplication in `CreateAcrylicNoiseShader` (`channel = bright ? 255 : 0`), removed the unintended 2-layer top-down sheen, restored single-layer Acrylic fill, and tuned subtle micro-grain alpha (`4..7` bright / `2..4` dark).

  * Removed the `16..28` Acrylic blur floor clamp and double-dampening (`0.72 * 0.42`) in `Render`, `DrawOpticalLiquidGlass`, and `EnsureOpticalBackdropCache` so the Glass blur slider visibly sweeps `0..36 px` (skipping `CreateBlur` at `0 px`).

* **Notifications Polish, WhatsApp BiDi/Sticker Fix & Auto-Dismiss (`Rendering/NotchRenderer.cs`, `Services/NotificationReminderService.cs`):**

  * Added `DismissNotification(id)` inside `OpenNotificationApp(uint id)` so clicking a notification opens the app and immediately clears it from the panel.

  * Added `SanitizeNotificationText` across both `DrawNotificationRowText` and `DrawAlertBanner` to strip WhatsApp Unicode BiDi isolates (`U+2066..U+2069`, `U+200E..U+200F`) and inline sticker/media object-replacement chars (`U+FFFC`/`U+FFFD`) while preserving `\u200D` ZWJ for compound emojis; escaped `×`, `✓`, and `·` as pure ASCII `\uXXXX` literals.

  * Upgraded notification body typography from thin `Medium` fallback (`_widgetSubFont`) to crisp real **SemiBold 12f** (`_compactFont`) at bright `subA = 240` for effortless legibility on dark Acrylic/Glass.

* **Hardware-Native Bluetooth Connected/Disconnected HUD (`Models/NotchFeatureModels.cs`, `Services/QuickControlsService.cs`, `Rendering/NotchRenderer.cs`):**

  * Added `HudPopupKind.Bluetooth` triggered on Bluetooth audio output connect/disconnect (pure notch HUD reaction, not a notification).

  * Designed an Apple Dynamic Island–style hardware pill: subtle recessed circular medallion with monochrome `Headphones` glyph, clean two-line device name + understated status, and a minimal circular status ring (`#30D158` emerald check on connect, muted grey ring on disconnect).

* **Anti-Skip Synced Lyrics, Soothing Glow, Custom Lyrics Font & Velvety Ambient Album Mesh (`Rendering/NotchRenderer.cs`, `Models/NotchConfig.cs`, `UI/SettingsWindow.xaml(.cs)`, `Services/MediaService.cs`):**

  * Added `+120ms` perceptual lead and sequential 1-by-1 line stepping in `DrawInlineLyricsBlock` so fast songs never skip rapid lyric lines (while still snapping on manual seek), paired with `13px` cubic glide, opacity cross-fade, completely borderless/boxless floating lyrics directly on the notch surface, a diffused elliptical radial aura behind the active line, a visible dual-layer soothing glow (`10.5f` wide bloom + `3.2f` tight backlight), and smart auto-fit scaling (`16f` → `12.6f`) + balanced 2-line word-wrap so full lyrics never truncate with `...`, dimension-responsive scaling across any Expanded/Collapsed width & height (smoothly scaling typography, vertical spacing, aura, and Bluetooth HUD proportions from `340×140` up to `760×360`), smooth 60fps lyric sync, and lag-free Settings window opening.

  * Added `LyricsFontFamily` setting (`Default`, `Segoe UI Variable`, `Georgia`, `Palatino Linotype`, `Bahnschrift`, `Trebuchet MS`, `Cascadia Mono`, `Segoe Script`) driving dedicated `_lyricActiveFont` (`14.5f`) and `_lyricSubFont` (`11.2f`).
s
  * Replaced the streaky `38×7` horizontal blur crop in `GetOrBuildAlbumArtBackdrop` with an Apple Music–style full-artwork isotropic mirrored Gaussian mesh (`42×42`, `CreateDeepVibrancyMatrix(1.68f, 0.78f)`) + soft cinema vignette scrim and slow breathing drift, enabled across translucent Glass/Acrylic as well.

* **Candy Glass Shader, On-Your-Calls Pill, ColorZilla Eyedropper, Performance Default & Zero-Lag Polish (`Rendering/NotchRenderer.cs`, `Services/QuickControlsService.cs`, `Services/GlobalHotkeyService.cs`, `Services/CallsPrivacyService.cs`, `Services/LauncherCaptureService.cs`, `Windowing/NotchWindow.cs`):**

  * **Candy Glass & Optical Glass (`Rendering/NotchRenderer.cs`):** Replaced the flat pastel Candy Glass overlay with a compiled `SKRuntimeEffect` SkSL iridescent liquid-pearl swirl shader over live refracted glass plus delicate floating translucent soap-bubble rings and a soft readability scrim.

  * **On Your Calls Collapsed Pill (`Rendering/NotchRenderer.cs`, `Services/CallsPrivacyService.cs`, `Windowing/NotchWindow.cs`):** Added WASAPI `IAudioSessionManager2` / `IAudioSessionControl2` active capture session detection alongside `CapabilityAccessManager` for Discord, WhatsApp, Meet, Zoom, and Teams; added 1-second collapsed timer repaints in `UpdateCallsState`; and styled the collapsed pill with a green `Mic` / red `MicOff` icon, live `0:04` elapsed timer, and `live` / `muted` badge.

  * **ColorZilla-Style Color Picker & Real-Color HUD (`Services/LauncherCaptureService.cs`, `Rendering/NotchRenderer.cs`):** Replaced the `+` crosshair with a precision circular target ring (`Cursors.None` + hollow center aperture + live floating swatch & `#RRGGBB` pill) and updated `DrawHudPopupPill` (`HudPopupKind.ColorPicker`) to display the actual copied color swatch and hex code instead of the Settings accent color.

  * **Native Whole-Screen MP4 Recording (`Services/LauncherCaptureService.cs`):** Replaced the `Win+Alt+R` Xbox Game Bar keystroke stub in `ToggleRecording()` with a native Windows Media Foundation `IMFSinkWriter` H.264 MP4 recorder (`MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = 1` for NVIDIA hardware encoding when available), capturing the full target monitor at 30 fps to `Videos\MyNotch\MyNotch_yyyyMMdd_HHmmss.mp4` and automatically revealing the saved `.mp4` in Explorer when recording stops.

  * **Shortcuts, Power Default & Zero-Lag Open/Close (`Services/QuickControlsService.cs`, `Services/GlobalHotkeyService.cs`, `Services/LauncherCaptureService.cs`, `Windowing/NotchWindow.cs`):** Removed Caps Lock On/Off HUD popups, stopped `Win+Shift+S` interference (no `RegisterHotKey` hijack and no killing `SnippingTool` stubs), locked default Power Mode to **Performance** (`HighPerformanceScheme`) on startup, skipped synchronous DXGI backdrop capture on `SetExpanded` frame 0, and passed `redraw: false` to `SetWindowRgn` during spring animations for zero-lag open/close.

* **PC Deck App Launch & Foreground Focus Fix (`App.xaml.cs`, `Services/TaskbarAppService.cs`):** Wired `_pcDeckService.LaunchTaskbarAppRequested` to `_taskbarService.ActivateOrLaunch(..., forceFocus: true)`, added `AttachThreadInput` + `AllowSetForegroundWindow` foreground switching so phone taps reliably bring running PC apps to the front, set `WorkingDirectory` when launching executables, and stripped raw `.Root` suffixes from UWP app display names (e.g., `WhatsApp.Root` → `WhatsApp`).

* **PC Deck Browser Search Bar (`Services/PcDeckService.cs`):** Added a compact URL & web search bar inside the PC Deck **Apps** tab (`browser_search` WebSocket command). Tapping any browser tile (Chrome, Edge, Brave, Firefox, etc.) focuses/launches it and binds the search bar to that browser; submitting a query or domain safely validates `http`/`https` schemes, passes URLs via `ProcessStartInfo.ArgumentList` (zero argument injection), and opens results directly on the PC screen.
  
  * **Native Glass Overhaul for Agents & Quick Controls (`Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`):** Replaced neon-bordered Quick Controls tiles with uniform macOS Control Center frosted glass surfaces (color strictly in circular icon badges), fixed the vertical slider percentage dark-on-dark contrast bug at ~80–86% using exact fill-edge geometry, refined the bottom power segmented bar with an inset elevated glass thumb, and unified the Agents filter bar into a single recessed segmented strip with subtle 4.5px status dots and frameless frosted rows.
  
  * **Optical Liquid Glass & Pearlescent Candy Glass Overhaul (`Rendering/NotchRenderer.cs`):** Fixed the SkiaSharp SKSL premultiplied-alpha bug in `CandyGlassIridescentEffect` that caused opaque neon pink/cyan spirals, removed floating soap-bubble rings, replaced with a soft see-through pearlescent thin-film refraction shader matching NotchPixel's Candy Glass aesthetic, tuned `EnsureOpticalBackdropCache` blur sigma (`0.36x` on half-res buffer) so live desktop refraction stays crisp instead of flat grey, and upgraded `LiquidGlassOpticalEffect` with a 24px curved-lens bezel, RGB chromatic dispersion, subtle center magnification, and anisotropic specular Fresnel highlights.
  
  * **Persistent File Shelf (`Services/FileShelfService.cs`):** Persisted File Shelf entries atomically to `%LOCALAPPDATA%\MyNotch\shelf.json` (`AddPaths`, `RemoveFile`, `ClearAll`) and restored them on startup with automatic pruning of deleted paths so shelf items stay pinned across app and PC restarts until explicitly removed.
  
  * **Idle Memory & Native Cache Trimming (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, `Services/FileShelfService.cs`):** Added `NotchRenderer.TrimIdleCaches` (releasing unused DXGI/Skia optical backdrop textures, stale album-art backdrops, transition snapshots, and calling `SKGraphics.PurgeResourceCache()`), auto-released optical caches immediately when switching off Live Glass, wired a zero-stutter one-shot `TIMER_IDLE_TRIM` (20s after collapse) in `NotchWindow.cs` that triggers non-blocking `GC.Collect(2, Optimized)` + `SetProcessWorkingSetSizeEx`, and added stale-path auto-pruning in `FileShelfService.OpenFile`.

### 10. Island Mode Top-Edge Handle Geometry & Capsule Overhaul (`NotchWindow.cs`, `NotchRenderer.cs`)
- **Fixed Top-Edge Anchor (`NotchWindow.cs`)**: Updated `TargetTopMargin` to tuck cleanly to `0f` whenever `EffectiveHiddenUntilHover && !_isExpanded` is active (covering `HiddenUntilHover`, fullscreen `TopEdgeHandle`, and `IsOverlapHandleActive` uniformly), preventing Island mode from floating `8–12px` down in the middle of maximized browser tab strips.
- **Generous Top-Edge Hit Zone (`NotchWindow.cs`)**: Expanded the `hiddenPeek` hover input region height from `8f` to `10f` starting at `y = 0` so slamming the cursor to the top monitor edge reliably wakes the Island pill.
- **Refined Floating Island Capsule (`NotchRenderer.cs`)**: Replaced the stretched `104×5px` triple-line needle-inside-a-box Island handle in `DrawHiddenHandle` with a compact `68–80×6px` full-stadium obsidian glass capsule (`2.5px` below the top edge) featuring a subtle dark depth halo for bright wallpapers and a crisp `0.9px` inset specular rim for dark browser title bars (leaving `IslandMode.Notch` concave-ear handle unchanged).
- **Fixed Island Hover-Collapse Oscillation (`NotchWindow.cs`)**: Bridged the top-edge input region (`y = 0..pillTop`) in `UpdateInputRegion` whenever Island mode is expanded or transitioning from a top-edge handle (`bridgeTopEdge = !isNotch && (_isExpanded || EffectiveHiddenUntilHover)`), eliminating the `WM_MOUSELEAVE` → collapse → re-hover bounce loop when hovering the top edge of the screen.

### 11. Always-Visible Music Tab Lyrics Toggle (`NotchRenderer.cs`, `NotchWindow.cs`)
- **Consistent Music Header (`NotchRenderer.cs`)**: Removed the `media.HasSession` hide condition on the top-left circular Lyrics toggle (`¶`) so it stays visible and clickable on the Music tab whenever `EnableSyncedLyrics` is enabled (matching the top-right Palette button size and rim styling even in the "Nothing Playing" state), and wired `LyricsToggle: lyricsRect` into the empty-music `NotchHitLayout`.
- **Safe Armed Toggle (`NotchWindow.cs`)**: Guarded `lyricsExtra` height expansion on `&& _mediaState.HasSession` and updated `UpdateMediaState` to animate height on session start/stop without wiping `_showLyrics`, so toggling Lyrics while idle arms it cleanly for the next track without adding blank space.

### 12. Native Windows Volume Bar Suppression & Smart Screenshot Visibility (`QuickControlsService.cs`, `NotchWindow.cs`, `SettingsWindow.xaml`)
- **Single Volume HUD While Running (`QuickControlsService.cs`)**: Intercepted `VK_VOLUME_UP`, `VK_VOLUME_DOWN`, and `VK_VOLUME_MUTE` inside the existing `WH_KEYBOARD_LL` hook whenever Status HUD Pop-ups are enabled, adjusting CoreAudio directly in native 2% steps (auto-unmuting on Volume Up) and swallowing the key so Windows 11's duplicate bottom-center volume bar never appears. Exiting MyNotch or disabling Status HUD Pop-ups immediately restores the native Windows volume bar with zero registry edits.
- **Fixed Acrylic + Smart Screenshot Visibility (`NotchWindow.cs`, `QuickControlsService.cs`)**: Excluded `NotchThemePreset.Acrylic` from `WantsOpticalRefraction()` so Acrylic never sets `WDA_EXCLUDEFROMCAPTURE` or runs unnecessary DXGI screen capture in Smart (`Auto`) mode — making Acrylic always visible in screenshots and reducing GPU/RAM overhead. Added `Win+Shift+S` detection alongside `PrintScreen` in `OnLowLevelKeyboard` so Liquid/Candy Glass also auto-reveals cleanly during Snipping Tool captures.
- **Clearer Settings Labels (`SettingsWindow.xaml`)**: Simplified the screenshot visibility segmented control to **Always visible | Smart | Always hidden** with plain-English description text.


## 2026-12-17 — PC Deck Single Server Phone Transfer, Installable Mobile PWA & LAN Hardening (Phase 1)

* **One Server, One QR (`Services/FileShelfService.cs`, `Services/PcDeckService.cs`, `App.xaml.cs`):** Removed the second HTTP listener, session token, transfer QR and clipboard timer from `FileShelfService`. The Shelf `Send to phone` pill now calls `PcDeckService.ToggleQr()` and the QR popover closes via `HideQr()`. `FileShelfService.ApplyPhoneTransfer(PcDeckState)` mirrors PC Deck's single pairing QR into the Shelf popover. `ToggleQr()` also no longer flips the QR off right after `Start()` turns it on.
* **Files Tab Parity (`Services/PcDeckService.cs`):** Added `GET /shelf/list` (shelf files + PC clipboard), `GET /shelf/download/{id}` (`?id=` still accepted), `POST /shelf/upload` and `POST /shelf/text` (text to PC clipboard). The PWA Files tab gained a Text-to-PC card and a PC clipboard card with a copy fallback that works on plain-HTTP LAN.
* **Installable PWA (`Services/PcDeckService.cs`):** `/manifest.json` reports `MyNotch Deck` / `MyNotch`, `display: standalone`, `#0D0F14` background and theme colors, and full-bleed `any maskable` 192/512 PNG icons. Added a 180px `/apple-touch-icon.png` for iOS. Removed the `/sw.js` route and the service-worker registration, which browsers reject over plain-HTTP LAN IPs.
* **Localhost/LAN Hardening (`Services/PcDeckService.cs`):** All `/shelf/*` routes return `401` without a valid paired token. Accepted connections are limited to loopback and RFC1918/link-local peers. Upload names strip path separators, control and invalid characters, trailing dots/spaces and reserved DOS device names, and are capped at 160 characters. Upload stays capped at 512 MB and text at 1 MB. Nothing logs file contents, text, call data or tokens.
* **Unchanged:** `Rendering/NotchRenderer.cs`, `Rendering/NotchRenderer.Modules.cs`, `Windowing/NotchWindow.cs`, `Services/QuickControlsService.cs`, the `shelf.json` format and the `config.json` schema. The `#v-apps` browser search bar is untouched.
* **Verification:** `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors. It was built to a separate output folder because a running `MyNotch.exe` locks `bin\Release`. Embedded page scripts pass `node --check`, and the manifest parses as valid JSON. A loopback harness against the live `PcDeckService` passed 25/25 checks: 401 on unauthenticated `/shelf/*`, traversal and reserved-name sanitizing, the 600 MB rejection, text, download 404s, manifest, icons, and the removed service worker.
## 2026-12-17 — Settings Help & About Pages (Phase 2)

* **Help Page (`UI/SettingsWindow.xaml`):** Added a `SUPPORT` sidebar group with `Help` and `About` nav items. The Help page has step-by-step cards for connecting a phone to PC Deck (same Wi-Fi, single QR scan, approval, Add to Home Screen), the File Shelf and Send to Phone, a quick reference for modules, screenshot visibility and the Status HUD, and troubleshooting for firewall, public-network and pairing issues.
* **About Page (`UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`):** Shows the app name, a version badge read from `AppRegistrationService.GetCurrentVersion()`, "Built by Goatissues", a short project description, and Discord and X link pills with inline vector icons, hover lift and a copy-link button. `OpenSocialLinkClicked` opens links with `Process.Start(UseShellExecute = true)`. If that fails, it copies the link to the clipboard and shows a status message.
* **Locked Neutral Theme:** Help and About use a dedicated `Lock*` brush and style set with fixed colors, so they never read the user's accent or theme brushes. Existing `x:Name` elements are unchanged.
* **Navigation:** `NavCategoryChanged` shows the new pages, sets the title to Help or About, and collapses the live preview card on those two pages. Help and About are not part of the search index, so searching still jumps to matching pages.
* **Unchanged:** `Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, `Services/QuickControlsService.cs`, the `config.json` schema, and existing settings controls.
* **Verification:** `UI/SettingsWindow.xaml` is well-formed XML. `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors, output to a separate folder because the running app locks `bin\Release`. The new resources and pages parsed and applied to a live window with no runtime errors. Both brand icon paths and the new nav icon paths parse with WPF's geometry parser. Visual clipping on each tab was not checked on screen; the pages sit inside the existing scroll host.
## 2026-12-17 — Settings Chrome Polish & About Product Page (Phase 3)

* **Sidebar Version Pill (`UI/SettingsWindow.xaml`, `UI/SettingsWindow.xaml.cs`):** Replaced the hardcoded `BETA` pill next to the sidebar `MyNotch` wordmark with `SidebarVersionText`. The constructor sets it from `AppRegistrationService.GetCurrentVersion()`, so it always matches the About page version.
* **Sidebar Nav Indicator:** Active bar tightened to 3×14px. The active item no longer switches to SemiBold, so labels stop shifting width when selected.
* **Chrome Dividers:** Settings dividers (`DividerBrush`) and card borders were already fixed `#14FFFFFF` and 18/16 card padding. These were left as they are to avoid changing existing pages.
* **About Page Rebuilt (`UI/SettingsWindow.xaml`):** Four sections on the locked neutral palette, with no outer wrapper around inner boxes:
  * **Hero card:** 44×44 emblem drawn in XAML, `MyNotch` at 22px Bold, a `v{version}` badge in Cascadia Mono (`AboutVersionText`), and the subtitle. Right side has `Check for Updates` (`AboutCheckUpdatesBtn`) and `GitHub`.
  * **About MyNotch card:** two paragraphs on the origin (not a NotchPixel clone) and the stack (.NET 10, SkiaSharp, DirectComposition/DXGI, PC Deck, File Shelf, AI Agents HUD, native controls).
  * **Highlights:** 2×2 bordered tiles (Native Performance, 100% Local & Private, Crafted for Windows, Free Forever).
  * **Connect & Works:** three flat rows with 36×36 brand badges (Discord #5865F2, X #000000, GitHub #181717), titles and handles, an external-link arrow, and an inline copy button on the right of each row.
* **Locked Styles:** `LockLinkPill` was replaced with `LockGhostButton`, `LockSolidButton`, and `LockRowButton`. All use fixed colors, and hover uses only the neutral shadow, with no neon glow.
* **Update Check (`UI/SettingsWindow.xaml.cs`):** `AboutCheckUpdatesClicked` runs the existing `UpdateService.CheckForUpdateAsync()` and shows the result in the About hero. If an update is available, it points the user to Settings → General to install. The install flow stays on the General page.
* **Link Handler:** `OpenSocialLinkClicked` was renamed to `OpenExternalLinkClicked`, and it now handles the GitHub button too. It still uses `Process.Start(UseShellExecute = true)`, with a copy fallback.
* **Protected Controls:** No existing `x:Name` was removed or renamed. `LyricsFontCombo`, `MiniPreviewGlassTint`, `MiniPreviewBlurLayer`, `CaptureVisibleRadio`, `CaptureAutoRadio`, and `CaptureHiddenRadio` are unchanged. `Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, and `Services/QuickControlsService.cs` were not touched.
* **Verification:** `UI/SettingsWindow.xaml` is well-formed XML. All 23 inline `Path` data strings parse with WPF's geometry parser. The About page parses and its templates apply on a live window. `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors, built to a separate output folder because the running app locks `bin\Release`.
* **Not Verified On Screen:** I did not view the rendered About layout or check each sidebar tab for clipping. The About page sits inside the existing scroll area.
## 2026-12-17 — Razor-Sharp Typography, Weight Ramp & Tab Micro-Transitions (Phase 4)

* **Clean UI Typeface (`Rendering/NotchRenderer.cs`):** The default `Segoe UI` request now resolves to `Segoe UI Variable` when installed, then `Segoe UI Variable Text`, and falls back to `Segoe UI`. This machine has `Segoe UI Variable Text` but no bare `Segoe UI Variable` family, so it resolves to Variable Text here. Custom font choices are kept as they are.
* **Crisper Glyph Rasterization:** `CreateRendererFont` now uses `SKFontHinting.Slight`, `SKFontEdging.Antialias`, and `Subpixel = true`, replacing `None` and the raw edging value.
* **Readable Size Floor:** Body and metadata text (`_smallFont`) rose from 10.5px to 11.5px Regular. Small SemiBold labels (`_smallMediumFont`) rose to 11.2px.
* **Weight Ramp:** Panel titles and the header and music titles moved from Bold 700 to SemiBold 600. Widget subtitles moved from Medium to Regular 400. Notification bodies moved from SemiBold to a new Regular 12.5px `_notifBodyFont`. Notification bodies remain bright (alpha 240). Audio & Calls device labels were already SemiBold, so they were not changed.
* **Contrast Floor:** Control tile subtitles were raised from alpha 126/168 to 160/200 so they stay above 4.5:1 on dark glass.
* **Sites Domains (`Rendering/NotchRenderer.Modules.cs`):** New `ToDisplaySiteHost` strips `www.`, `mobile.`, `m.`, `music.`, `open.`, and `en.` from the card label, for example `music.youtube.com` → `youtube.com` and `en.wikipedia.org` → `wikipedia.org`. It only strips when a real domain remains, so `m.com` and `open.ai` are unchanged. The open-site dock still matches on the existing host key, so `WebDrawerService` was not changed.
* **Tab Micro-Transition (`Windowing/NotchWindow.cs`, `Rendering/NotchRenderer.cs`):**
  * On tab switch, the window records the previous tab and runs a 170ms transition on the existing `CompositionTarget.Rendering` loop, using the same render path as the spring animation.
  * The incoming tab body fades from 0 to 1 and slides from 6px to 0px with cubic ease-out, through `SaveLayer` and `Translate`. The top tab bar is not affected.
  * The active-tab indicator glides horizontally from the previous tab's position to the new one. Its own dot is suppressed during the glide, so only one dot is visible.
  * The loop stops once the transition ends and the springs settle, so idle CPU is unchanged. Transitions only run when the island is already expanded; opening from collapsed keeps the existing behavior.
* **Settings Typography (`UI/SettingsWindow.xaml`):** The root font is `Segoe UI Variable Text, Segoe UI Variable, Segoe UI`. Text formatting, ClearType, and layout rounding were already set on the root from earlier work.
* **Unchanged:** Liquid and Candy Glass shaders, Quick Controls, Agents filter bar, island capsule handle, Smart screenshot logic, single volume suppression, Lyrics toggle, PC Deck/Shelf hub, and the Help/About theme lock. `Models/NotchConfig.cs` was not changed because the renderer resolves the default. No Light or Thin weights were introduced.
* **Verification:** `UI/SettingsWindow.xaml` is well-formed XML. `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors, built to a separate output folder because the running app locks `bin\Release`. The Sites host cleanup was checked against the sample domains.
* **Not Verified On Screen:** I did not render the new font sizes, the tab transition, or the indicator glide. Larger text may tighten some fixed-width chips, and the 170ms animation should be checked by eye. Tabular numerals for timestamps are not enabled, because SkiaSharp does not expose an OpenType feature toggle here.
## 2026-12-17 - Live Talking Fix, Resource Pass, Privacy Hardening & v1.1.0 Release (Phase 5)

* **Live Talking Pill (`Services/CallsPrivacyService.cs`, `Windowing/NotchWindow.cs`):**
  * Mic detection in the ConsentStore now accepts `LastUsedTimeStop == 0` or a `Stop` older than `Start`. Before, a refreshed `Start` with a stale `Stop` was missed, which most likely caused the pill to fall back to the resting face. The live cause was not reproduced because no mic session was active during testing.
  * An active call now runs a 1000 ms progress tick. The elapsed time is extrapolated from the last poll (`GetLiveCallsState`), so it ticks every second even without music. Before, it only updated on the 900 ms poll, and only when media was playing.
  * `UpdateCallsState` reconciles the progress timer, so it stops as soon as the mic is released.
  * The poll runs every 900 ms during a call, while a camera is active, or with the Calls tab open. Otherwise it runs every 2000 ms.
* **Native Leak Fix (`Services/MediaService.cs`):** The album-art LRU fallback re-encoded PNG on every hit and never disposed the `SKData`. The `SKData` is now disposed after the image is decoded.
* **Optical Backdrop Release:** The DXGI backdrop and its timer are released on Windows session lock (`WTSRegisterSessionNotification`, `WM_WTSSESSION_CHANGE`) and restored on unlock. Release for Acrylic, hidden, and screenshot states is unchanged.
* **Collapsed Redraws (`Windowing/NotchWindow.cs`):** The 1 s system-status sample no longer forces a frame while collapsed when the rounded readout, minute, and weather fields are unchanged. Expanded views still render on every sample.
* **Privacy - Clipboard Images (`Services/ClipboardHistoryService.cs`):** Clipboard images are encrypted at rest with Windows DPAPI as `.dpapi` files. Thumbnails and copy-back decrypt in memory. Legacy plaintext `.png` files are migrated and deleted on load.
* **Privacy - App Log (`Services/AppLog.cs`):** Exceptions log only the type, HResult, and up to six method names. Messages and paths are no longer written. The log is capped at 1 MB and restarts when it exceeds the cap.
* **Privacy - Log Context:** Removed site hosts, Start Menu and taskbar app names, and notification app names from log context strings in `WebDrawerService`, `TaskbarAppService`, and `NotificationReminderService`.
* **Privacy - Audited, No Change Needed:** The PC Deck device store holds only token hashes. `Clipboard` text is already DPAPI-protected. The calls service writes no audio or call logs.
* **Release (`MyNotch.csproj`, `obfuscar.xml`, `UI/WhatsNewWindow.xaml`):**
  * Version bumped to 1.1.0 for `Version` and `InformationalVersion`.
  * Obfuscar now skips renaming for P/Invoke structs (`POINT`, `RECT`, `WNDCLASSEX`, `DATA_BLOB`, `PROPVARIANT`, `INPUT`, and others). `MyNotch.Models` (NotchConfig, ReminderItem) and `MyNotch.UI.*` (XAML `x:Name` fields) were already excluded.
  * `DebugType` is `none` for Release and the build is ReadyToRun single-file.
  * `UpdateService` targets `https://github.com/Goatissues/MyNotch` and downloads the `MyNotch.exe` asset with its `.sha256`, which matches `build-final.ps1`.
  * The What's New card now lists five v1.1.0 highlights.
* **Build & Smoke Test:**
  * `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors.
  * `build-final.ps1` produced `dist\MyNotch.exe` (92.34 MB, obfuscated, ReadyToRun, unsigned). SHA-256 `8A191F3958F369981F592CE109A4A9D9EE26BAECFCF745D069CA0520AEFC1A44`.
  * The obfuscated exe stayed running for 45+ seconds with no new exceptions in `app.log`.
  * The only logged error is `RegisterHotKey failed for Ctrl+Alt+M` (Win32 1409), which means another process already holds that combo. It is not caused by these changes.
* **Measured:** Steady idle is about 3.8% of one core over 30 s, after a 45 s warm-up, and private memory is about 320 MB. This is not zero, and it is not reduced from the previous build in this session. The remaining source has not been profiled. Candidates are the visualizer and ambient timers, the one-second telemetry sampling, and the per-frame render path.
* **Not Verified:** Live mic detection during a real call, clipboard image round-trip through DPAPI, session-lock release on a real lock, the rendered What's New layout, and the idle CPU target.

## 2026-12-17 - Shelf Drag-Out & PC Deck Mobile UI Overhaul

* **Shelf Drag-Out (`Windowing/NotchWindow.cs`):**
  * A left press on a Shelf file tile records `_pendingShelfDragItemId` and the logical start point. Opening still happens on mouse-up, so a click under 6 px opens the file as before.
  * Once the pointer moves 6 logical px or more with the left button held, `StartShelfFileDrag` resolves the path from `_shelfState.Files`, checks `File.Exists`, sets `_isDraggingShelfFile`, kills `TIMER_COLLAPSE`, calls `ReleaseCapture`, and runs `System.Windows.DragDrop.DoDragDrop` with a FileDrop `DataObject` (Copy | Move).
  * The `finally` block clears `_isDraggingShelfFile` and `_pendingShelfDragItemId`. While a drag is active, `WM_MOUSELEAVE` and the collapse timer are ignored. After the drag, the collapse timer starts only if the pointer is outside the window.
* **Reveal in File Explorer:** Right-click on a Shelf tile or its remove button raises `ShelfRevealFileRequested`. `FileShelfService.RevealFile` runs `explorer.exe /select,"<path>"`. `App.xaml.cs` wires the event.
* **PC Deck Brightness (`Services/PcDeckService.cs`, `App.xaml.cs`):** New `brightness` WebSocket command (`value` 0–100) raises `BrightnessSetRequested`, which calls `QuickControlsService.SetBrightnessPercent`. Existing command names are unchanged.
* **PC Deck Mobile UI (`Services/PcDeckService.cs`, `BuildPwaHtml`):**
  * Matte obsidian palette: `#090A0D` background, `#13151B` cards, 1px `rgba(255,255,255,.08)` borders, `#F4F5F7` text, `#9BA3B0` secondary, `#22C55E` live dot, `#EF4444` destructive. No gradients, glows, or CDN calls. The system font stack, tabular numerals, `viewport-fit=cover`, and safe-area padding are applied.
  * Header: MyNotch wordmark, connection dot (green live, amber connecting, grey off), and a battery and latency pill. A red REC pill appears while recording. Latency is a timed `/auth-check` request every 4 s.
  * Frosted bottom nav (`backdrop-filter: blur(16px)`) with four 52 px tabs (Remote, Media, Apps, Files) and 1.5 px icons.
  * Remote: trackpad with the existing gesture logic, Left and Right click, keyboard drawer, quick tiles (Lock, Sleep, Screenshot, Brightness slider), System stats, Modes (Game, Present, Movie, Work), Restart and Shut down with arm-to-confirm, Appearance, install card, and Unpair.
  * Media: album art thumbnail, title and artist, scrub, Previous / Play-Pause / Next pills, and a mute button with a volume slider.
  * Apps: 44 px browser search bar at the top of `#v-apps`, then the app grid.
  * Files: "Send to PC" card with tap-to-pick or drag-and-drop, a live progress bar, and status text. Below it are the text-to-clipboard card, the PC clipboard card, and the PC Shelf list with extension badges, sizes, and a one-tap Get button.
  * Motion: 160 ms `cubic-bezier(0.22,1,0.36,1)` on presses and tab changes, `navigator.vibrate?.(8)` on button taps (not on the trackpad), and `overflow-x:hidden` on the app and views.
  * Removed: the Frosted surface option (the Appearance control is now Dark, Auto, Light; a saved Frosted setting falls back to Dark), the album-art background blur, the separate PC and Modes tabs (folded into Remote), and the header install button (the install card remains in Remote).
* **Unchanged:** WebSocket command names, `/shelf/*` token auth, the `/manifest.json` and Apple and Android Add-to-Home-Screen tags, no Service Worker, the `#v-apps` browser search bar, and the pairing and waiting pages.
* **Verification:**
  * All three embedded `<script>` blocks in `PcDeckService.cs` pass `node --check` (with the C# `{{token}}` placeholders replaced).
  * Every `getElementById` target in the new PWA exists in its markup, except `recBtnLbl`, which `renderMode` creates at runtime.
  * `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors.
  * `build-final.ps1` produced `dist\MyNotch.exe` (92.34 MB, obfuscated, ReadyToRun, unsigned). SHA-256 `18E7C74E0326838E1CD6F4D1B5265842FB611E0B1CB422A4D54DE2B5351C7D1E`, written to `dist\MyNotch.exe.sha256`.
* **Not Verified:** Drag-out into Explorer, a browser, or chat apps on a real desktop session, which needs a manual test. Mobile layout at 360–430 px, the no-horizontal-overflow check, and zero console errors in a real phone browser. The brightness slider is set-only, because the PC does not send the current brightness in telemetry, so it starts at 50%. Brightness only takes effect on monitors that support DDC/CI.

## 2026-12-18 - Fluid Motion Overhaul, Zero-Allocation Render Pass & Live RAM/CPU Benchmark (Phase 6)

* **Frame Pacing (`Windowing/NotchWindow.cs`):**
  * Balanced frame gate relaxed from `1/60 s` to `1/64 s` so 60 Hz VSync jitter no longer halves the frame rate. Fluid (default) was already ungated.
  * `dt` is clamped to `[1/240 s, 1/30 s]`, so a single GC pause cannot teleport a spring to its target.
* **Spring Feel (`Windowing/NotchWindow.cs`):**
  * Stiffness is `135 + smoothing * 115` (was `240 + smoothing * 260`).
  * Damping ratio is 0.86 on expand (was 0.78), 0.90 when morphing out of the top-edge handle (was 0.84), and 0.94 on collapse (unchanged).
  * Settle thresholds are `0.25 px` position and `0.5 px/s` velocity. Measured 2% settle time is roughly 0.33–0.37 s (was about 0.25–0.29 s).
  * Tab transition is 0.24 s (was 0.17 s).
  * The idle trim timer is also armed once at launch, so startup-only caches are released about 20 s after start.
* **Region Stutter (`Windowing/NotchWindow.cs`):** While animating, one cached union of the start and target silhouettes (24/16 px pad, Island top-edge bridge kept) replaces the per-frame `SetWindowRgn`. The tight silhouette is applied once on settle or on a layout change. `EnsureAnimationTicking()` consolidates the three animation-start sites.
* **Choreography (`Rendering/NotchRenderer.cs`, `NotchRenderFrame.IsCollapsing`):**
  * Expanded content scale-blooms 0.93 → 1.00, coupled to shell progress.
  * Content alpha fades in from progress 0.25 on expand, and fades out from 0.30 on collapse (faster).
  * Tab switch: the outgoing body slides away and fades out, the incoming body fades in with cubic-out and glides ±12 px by tab-index direction, and the indicator dot uses a critically damped spring ease.
* **Allocation Pass (`Rendering/NotchRenderer.cs`):** Cached the ambient petal, glint, ring-glyph, and Focus-badge paths (the Focus crescent uses clip difference instead of `SKPath.Op`). Removed per-frame artwork `SKRoundRect`. Cached the optical sharp, soft, and lens shaders, rebuilt only when inputs change. Still allocated per frame: the CandyGlass iridescence runtime shader (animated `uTime`) and static icon helpers in `NotchRenderer.Modules.cs`.
* **Build:** `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors. `build-final.ps1` produced `dist\MyNotch.exe` at 92.34 MB, SHA-256 `B8DC2A3019D3EDD626B799B6D09A56B1F57B4646605911735FA2E6C542C721FA`.
* **Live Benchmark (`dist\MyNotch.exe`, 16 logical cores, live config = Acrylic):**
  * Warm-up (0–10 s): 2.35% average CPU during startup.
  * Settled idle (15–45 s): 0.13% average CPU (gate ≤ 0.5%). Private 253–256 MB, flat. Working set 327 MB until the idle trim at about 22 s. Handles 1250 flat.
  * Post-idle trim (50–65 s): 0.14% average CPU. Working set 43 → 57 MB, regrowing toward a plateau of about 55 MB. Private 253–257 MB, flat. Handles 1250 → 1246.
  * 150 s soak: working set plateaus near 55 MB from 70 s to 150 s, private stays 254–259 MB, handles decline 1251 → 1218, and settled CPU stays around 0.1%. No crash lines.
  * Glass preset (copied config, Auto capture, pre-trim build): settled CPU about 0.17%.
  * One pre-trim run showed a one-time +20 MB, 1% CPU step at about 50 s. It plateaued and did not recur in later runs. Cause not identified.
  * `RegisterHotKey` for Ctrl+Alt+M fails with Win32 1409 at every launch, meaning another app holds the hotkey. It is logged, not a crash.
* **Not Verified:** Live frame pacing and DWM stutter during expand, collapse, and tab switch. These need visual capture, and the benchmark above only covers idle. Collapsed Glass presets still refresh the DXGI lens at 500 ms, which is not disabled.
* **Open:** The Shelf drag-out is `DragDropEffects.Copy | Move` (`Windowing/NotchWindow.cs`, documented as such on 2026-12-17). It is not Copy-only, and it was left unchanged.

## 2026-12-18 - Final Polish, High-Load Composition & Copy-Only Shelf Drag-Out (Phase 7, v1.1.0)

* **Expanded Content Clip (`Rendering/NotchRenderer.cs`):** The expanded body and tab transition are wrapped in `canvas.ClipPath(_pillPath, Intersect, antialias: true)` before the scale-bloom transform, so text and cards never bleed past the animated pill border. The clip sits outside the bloom so the pill edge stays exact. `Render` already clips the whole content layer to the same path, so this is explicit belt-and-braces with no visible change.
* **Fade Curves (`Rendering/NotchRenderer.cs`):**
  * Expand: content alpha maps shell progress 0.30 → 1.0 to 0 → 1.
  * Collapse: content alpha maps shell progress 1.0 → 0.50 to 1 → 0, so content is gone before the shell narrows.
  * Content is drawn only above progress 0.30 on expand and above 0.50 on collapse.
* **Gaming / Fullscreen GPU Guard (`Windowing/NotchWindow.cs`):** `WantsOpticalRefraction()` returns false while the notch is in fullscreen, so DXGI capture and its GPU readbacks pause. The frame falls back to the existing non-capture GPU glass surface. Entering fullscreen releases the lens with no readbacks. Leaving fullscreen resumes capture through the existing timer, with no synchronous forced capture. Desktop and shell windows and MyNotch's own PID are already excluded by `FullscreenMonitorService`.
* **Animation Deferral (`Windowing/NotchWindow.cs`):** Non-critical repaints are skipped while `_isAnimating`:
  * The progress/visualizer timer and media, lyrics, and status updates no longer add a second paint per vsync. The animation tick already repaints, so the new state appears on the next frame.
  * The DXGI lens recapture was already gated on `_isAnimating` and is unchanged.
  * The idle-trim timer re-arms for 1.5 s instead of dropping its trim.
* **GC / Page-Fault Protection (`Windowing/NotchWindow.cs`):**
  * The one-time startup trim still runs 20 s after launch. It runs `GC.Collect` (non-blocking, compacting) plus `SetProcessWorkingSetSizeEx`.
  * Later idle trims run only a non-blocking `GC.Collect(2, Optimized, blocking: false)`. Working-set trimming is never repeated.
  * `GCSettings.LatencyMode` is `SustainedLowLatency` only while an animation runs, and `Interactive` otherwise. This is best-effort and wrapped in try/catch.
* **Process Priority:** No code sets `PriorityClass`, so MyNotch stays at Normal.
* **Render Surface:** `Resize` reallocates the bitmap and swap-chain buffers only when the window pixel size changes. The window size is fixed during spring animation, so nothing is reallocated per frame.
* **Shelf Drag-Out (`Windowing/NotchWindow.cs`):** `DoDragDrop` now uses `DragDropEffects.Copy` only. This replaces `Copy | Move` and resolves the open item from the Phase 6 entry.
* **Build:** `dotnet build MyNotch.csproj -c Release` passes with 0 warnings and 0 errors.
* **Verification (`build-final.ps1`):** `dist\MyNotch.exe` is 92.35 MB, obfuscated, ReadyToRun, SHA-256 `9E1045709EB45C749A5002EFBC00785DB807A566A2DBFE3E926A2D5285AA5808`. A 30 s settled-idle check averaged 0.20% CPU over 15–30 s (gate ≤ 0.5%). Private memory held at 256–262 MB, and the one-time startup trim dropped working set from about 332 MB to about 38 MB at about 22 s. Handles held at 1271–1273, and there were 0 new crash lines. The only new log line is the pre-existing `RegisterHotKey` Ctrl+Alt+M conflict (Win32 1409).

## 2026-12-19 — Screen Recording Color/Monitor/GDI Fixes, Startup Power-Plan Respect & Hotkey/Z-Order Hygiene

* **Screen Recording Color Accuracy & H.264 Level (`Services/H264SinkWriter.cs`, `Services/ScreenRecordingCapture.cs`):**
  * Tagged both NV12 input and H.264 output media types in `H264SinkWriter.ConfigureVideoType` with explicit BT.709 limited-range VUI metadata (`MF_MT_YUV_MATRIX = BT709`, `MF_MT_VIDEO_NOMINAL_RANGE = 16–235`, `MF_MT_VIDEO_PRIMARIES = BT709`, `MF_MT_TRANSFER_FUNCTION = 709`) and added `Mp4ColorMetadata.TryInjectBt709Limited` to inject the 19-byte ISO/IEC 14496-12 `colr` (`nclx`, `1/1/1/0`) atom into `moov/.../avc1` after `FinishWriting()` (since Media Foundation's MP4 sink omits `colr` atoms).
  * Replaced the hardcoded H.264 Level 5.2 with dynamic level selection (`4.2` for ≤1080p60, `5.1` for 1080p120/1440p60, `5.2` above).
  * Configured `ID3D11VideoContext1` stream/output color spaces (`RgbFullG22NoneP709` → `YcbcrStudioG22LeftP709`) in `DxgiDesktopNv12Source.CreateProcessor`, added per-step DXGI setup/duplication diagnostics to `app.log`, and seeded frame 0 via one-shot GDI capture when DXGI starts on a static desktop so recordings never begin with solid black frames.
* **Screen Recording Display Targeting, GDI Fallback Pacing & Finalize Ordering (`Services/LauncherCaptureService.cs`, `App.xaml.cs`, `Services/ScreenRecorder.cs`, `Services/ScreenRecordingCapture.cs`):**
  * Updated `LauncherCaptureService.ToggleRecording(string? monitorDeviceName = null)` and wired `_config.MonitorDeviceName` from both `NotchWindow.LaunchRecordRequested` and `PcDeckService.RecordToggleRequested` so recording follows the selected display instead of always capturing the primary monitor.
  * Deferred `OpenRecordingsFolder()` to `OnRecorderEnded` so Explorer opens only after `FinishWriting()` finalizes the MP4.
  * Upgraded `Nv12Frame.FromBgra` to 2×2 box-averaged chroma parallelized across row pairs, capped GDI fallback from >60 fps presets down to 60 fps (`BitrateFor(..., 60)`), bounded `writerThread.Join(5_000)`, and disposed `_stop` cleanly in `ScreenRecorder.Run()`.
* **Power Plan, Hotkey Log Spam, Fullscreen Polling & Obfuscation Safety (`Services/QuickControlsService.cs`, `Services/GlobalHotkeyService.cs`, `Services/FullscreenMonitorService.cs`, `obfuscar.xml`):**
  * Removed silent startup `ApplyDefaultPerformanceModeSilently()` override so launching MyNotch leaves the user's active Windows Power Plan untouched, and changed unknown/OEM power scheme fallback in `ReadPowerScheme()` from `HighPerformance` to `Balanced`.
  * Cached last-applied hotkey arguments in `GlobalHotkeyService.Apply` to prevent repeated `RegisterHotKey` error `1409` log spam on unrelated live-config updates.
  * Added a 5-second TTL PID→process-name cache in `FullscreenMonitorService` to avoid calling `Process.GetProcessById` per window on every Z-order poll.
  * Added `obfuscar.xml` `<SkipType>` rules for `MyNotch.Services.MfNative*` and `MyNotch.Rendering.CompositionGlassHost*`.
* **Verification:** `dotnet build MyNotch.csproj` passed with `0 Warning(s), 0 Error(s)`. Live testing on `bin\Debug\net10.0-windows10.0.19041.0\MyNotch.exe` verified: Windows Power Plan stayed on **Balanced** on launch; Display 2 recording captured the selected display and opened Explorer after finalization; `MyNotch_20261219_143230.mp4` (`1080p @ 120 FPS`, 303 frames, 7 dropped via DXGI) reported `color_range=tv`, `color_space=bt709`, `color_transfer=bt709`, `color_primaries=bt709`; dragging opacity (`77% → 54%`) added `0` new `1409` lines to `app.log` (`3,881` lines unchanged).

## 2026-12-19 (Follow-up) — Security Hardening Pass (`UpdateService.cs`, `PcDeckService.cs`, `AgentsLoopbackService.cs`, `WebDrawerService.cs`)

* **Auto-Updater Supply-Chain & Path Hardening (`Services/UpdateService.cs`):**
  * Enforced `IsTrustedGitHubHttpsUrl` (`https://` on `github.com`, `api.github.com`, or `*.githubusercontent.com`) on `DownloadUrl`, post-redirect `RequestUri`, and `Sha256Url`; sanitized `AssetFileName` via `Path.GetFileName`.
  * Made SHA-256 verification fail-closed (cancels update if the `.sha256` asset is missing, untrusted, or malformed instead of skipping verification).
  * Replaced `ZipFile.ExtractToDirectory` with single-entry extraction of `MyNotch.exe` only (eliminating Zip-Slip surface) and added `IsSafeBatchPath` validation before generating `apply_update.cmd`.
* **PC Deck CSWSH / Cross-Origin POST & Timing Hardening (`Services/PcDeckService.cs`):**
  * Added `IsSameOriginOrNoOrigin` validating `Origin` against `Host` on `/ws` WebSocket upgrades and all `POST` endpoints (`/pair-request`, `/logout`, `/shelf/upload`, `/shelf/text`) to block cross-site WebSocket hijacking and cross-origin CSRF while keeping native/curl clients working.
  * Switched `IsValidPairCode` from `string.Equals` to `ConstantTimeStringEquals`.
* **Localhost Loopback API Hardening (`Services/AgentsLoopbackService.cs`):**
  * Added `IsTrustedLoopbackRequest` checking `Host` and `Origin` headers against loopback (`127.0.0.1`, `localhost`, `::1`) to block DNS rebinding and browser cross-origin `POST` attacks, and capped request bodies at `64 KB` (`413 Payload Too Large`) to prevent memory-exhaustion DoS.
* **Web Drawer URI & Argument Hardening (`Services/WebDrawerService.cs`):**
  * Restricted the WebView2 "Open in browser" `UseShellExecute = true` launch strictly to validated `http://` / `https://` URIs and switched Chromium `--app` fallback to `ProcessStartInfo.ArgumentList`.
* **Release Publish:** `dotnet publish -c Release -r win-x64 --self-contained true` (single-file, ReadyToRun, `DebugType=none`, no obfuscation) succeeded with `0 Warning(s), 0 Error(s)`. Updated `dist\MyNotch.exe` (`92.25 MB`) and `dist\MyNotch.exe.sha256` (`42D8CF292064AC2BE625CD361B3AF5F08D8201AFC6F47AE24FB5CA1818FE4A8D`).

## 2026-12-19 (Follow-up 2) — Live Sparkline Game Bar Redesign & Anti-Cheat-Safe ETW FPS Counter

* **Native ETW FPS Monitor (`Services/FpsMonitorService.cs`, `Services/SystemStatusService.cs`, `Models/SystemStatus.cs`, `App.xaml.cs`):**
  * Added zero-injection, anti-cheat-safe `FpsMonitorService` using native Win32 `advapi32.dll` ETW (`StartTraceW`, `EnableTraceEx2`, `OpenTraceW`, `ProcessTrace`, `ControlTraceW`) subscribing to `Microsoft-Windows-DXGI` (`Present_Start` / `PresentMultiplaneOverlay_Start`) and `Microsoft-Windows-D3D9` (`Present_Start`) events with an `unsafe` zero-allocation callback tracking foreground game PID presents.
  * Strictly on-demand lifecycle: the ETW session and background thread start only when `IsGameStripActive && GameStripShowFps` and tear down immediately when leaving fullscreen/Game Strip (0% idle desktop load). Degrades gracefully to `-- FPS` if the user lacks Administrator or *Performance Log Users* privileges.
* **Live Sparkline Telemetry HUD (`Rendering/NotchRenderer.cs`, `Windowing/NotchWindow.cs`, `Models/NotchConfig.cs`, `UI/SettingsWindow.xaml(.cs)`):**
  * Replaced the legacy static Game Strip with a content-sized (`MeasureGameStripWidth`), zero-dead-space horizontal HUD (`30px` tall, `15px` radius) featuring: left-anchored `FPS` + live waveform sparkline, `CPU %` + cyan sparkline, `GPU % · °C` + thermal-gradient sparkline (auto-omitted when GPU telemetry is unavailable), `RAM %` + circular radial progress ring, crisp Skia vector download arrow (`↓`, fixing the broken `☐` tofu glyph) + speed, and tabular clock separated by hairline `1px` dividers.
  * Surface-adaptive styling across all MyNotch themes (`Glass`, `Acrylic`, `CandyGlass`, `Rose`, `Lavender`, `Peach`, `Sakura`, `Graphite`, `Obsidian`, `FrostLight`, `Custom`), both `Notch` (aligned `activeFillet` ears) and `Island` modes, and `NumbersOnly` borderless readability scrim mode.
  * Reused pre-allocated `SKPath` / `SKPaint` instances (disposed in `Dispose()`), expanded `NotchConfig.MaxLogicalWidth` safely when `FullscreenBehavior == GameStrip`, added `GameStripShowFps` and `GameStripShowGpu` settings toggles, and updated `NotchWindow.IsSameCollapsedReadout` to repaint only when values actually change.
* **Calls Tab Header Vector Dot (`Rendering/NotchRenderer.Modules.cs`):** Replaced the missing `●` Unicode glyph (`1:02:57 ☐ Live` / `☐ Muted` / `☐ Voice` / `☐ Ready`) in `DrawCallsTab` with a crisp Skia vector circle (plus soft emerald halo when live and unmuted) and widened right-column title clipping reserve during active calls.
* **Game-Only Game Strip Filter (`Services/FullscreenMonitorService.cs`):** Added `NonGameProcessNames` (O(1) cached process-name filter covering browsers, video/media players, presentation/document viewers, IDEs, terminals, chat, and streaming tools) and excluded `QUNS_PRESENTATION_MODE` when `FullscreenBehavior == FullscreenBehavior.GameStrip`. Fullscreen YouTube/browser videos now keep Game Strip and ETW FPS off while tucking MyNotch neatly into the overlap top-edge handle; real exclusive-D3D and borderless games still activate Game Strip automatically.
* **Verification:** `dotnet build C:\mynotch\MyNotch.csproj -c Debug --no-restore -p:EnableSourceControlManagerQueries=false` passed with `0 Warning(s), 0 Error(s)`.
* **Play/Pause SMTC Desync & Chromium Hardware Fallback Fix (`Services/MediaService.cs`, `Windowing/NotchWindow.cs`):**
  * Fixed stale `IsPlaying` overwrite in `RefreshStateAsync()` by re-reading `session.GetPlaybackInfo()` and `session.GetTimelineProperties()` *after* awaiting `ReadThumbnailBytesAsync(...)`, and split `PlaybackInfoChanged` / `TimelinePropertiesChanged` onto a synchronous zero-I/O `RefreshPlaybackAndTimelineFast()` path.
  * Removed the `_mediaState.CanPlayPause` click gate in `NotchWindow.HitTestControl` so any active session (`_mediaState.HasSession`) keeps the Play/Pause button clickable even when Chromium/Brave transiently reports `CanPlayPause == false`.
  * Hardened `TogglePlayPauseAsync()` with an `Interlocked` re-entrancy guard (preventing double-taps), automatic stale/closed session re-acquisition via `SelectBestAllowedSession`, explicit `TryPauseAsync()` / `TryPlayAsync()` (with `TryTogglePlayPauseAsync()` fallback), a `150 ms` state-change verification, and an automatic native Windows hardware media-key fallback (`keybd_event(VK_MEDIA_PLAY_PAUSE, 0, KEYEVENTF_EXTENDEDKEY, 0)` + `KEYEVENTF_KEYUP`) whenever WinRT SMTC silently ignores the command.
* **Release Publish:** `dotnet publish -c Release -r win-x64 --self-contained true` (single-file, `IncludeNativeLibrariesForSelfExtract=true`, compressed, ReadyToRun, `DebugType=none`) succeeded with `0 Warning(s), 0 Error(s)`. Updated `dist\MyNotch.exe` (`92.28 MB`, smoke-tested live launch `RUNNING`) and `dist\MyNotch.exe.sha256` (`E50E083B396062C62C329ED85F65FAF7132FF876DBF454CCE42F593A329852B5`).
## v1.1.0 — Fluid Motion, Recording Suite, Fullscreen Liquid Glass & Media Polish (2026-12-19)
- **Fluid Motion & Runtime Optimization**: 60Hz VSync 1/64s frame gate, cached union SetWindowRgn envelope during spring transitions,  .93 -> 1.00 content scale-bloom, 220ms directional tab glide, 152 + smoothing * 125 spring tuning, zero per-frame Skia shader/path allocations, and idle memory trim (~38–55 MB settled RAM, ~0.13–0.20% idle CPU).
- **1-Click Live Stop Recording & High-FPS Presets**: Pulsing #0D0E12 REC m:ss ■ stop capsule on collapsed pill and top-edge bar, plus Auto60, 1080p60, 1080p120, 1440p60, and 4K60 recording presets with hardware-to-software fallback.
- **Fullscreen Liquid Glass & Zero-Shutter Transitions**: Enabled live DXGI optical refraction in fullscreen expanded/notification/HUD states, added frame-0 TryBitBltFallback seeding and pre-visibility swapchain mask updates, and cached _rimBlurFilter.
- **Play/Pause SMTC Reliability**: Fixed Chrome/YouTube double-toggle race and unbounded WinRT SMTC await deadlocks in Services\MediaService.cs with timeout-guarded SMTC calls, poll-based PlaybackStatus flip detection, and SendInput scan-code fallback.
- **HUD & UI Polish**: Dynamic measured label/subtitle spacing on Volume & Brightness HUD sliders (252px min HUD width), neutral backdrops during notifications/HUD/recording, removed legacy metaPill box behind track metadata, copy-only Shelf drag-out, 180ms hover-bounce cooldown, and Obfuscar-safe Settings font dropdown previews.
- **Release Package**: Hardened Obfuscar + ReadyToRun single-file dist\MyNotch.exe (SHA-256: C8C5BF669FB4AD51AB59B8308141BCB1B8D0E0760B9FF15BA894F4776A82BE4D).

## 2026-12-21 — Stability, Crash & Log-Spam Fixes (Zero Design Changes)
- **Fixed Fatal SKImage Use-After-Free Crash ( xc0000005 in sk_image_get_width):**
  - Services/MediaService.cs: Eliminated off-UI-thread stale AlbumArt capture in RefreshPlaybackAndTimelineFast and RefreshStateAsync (preserveLiveArt / UI-thread WithArtwork), validated IsValidImage (Handle != 0), and replaced immediate SKImage.Dispose() on track/artwork transitions with an 8-second deferred retirement queue (RetireAlbumArt / DrainRetiredArt) flushed cleanly in Dispose().
  - Services/PcDeckService.cs, Rendering/NotchRenderer.cs, Windowing/TaskbarPopoutWindow.cs: Added Handle != 0 and dimension guards in EncodeSkImagePng, UpdateMedia, GetOrBuildAlbumArtBackdrop, DrawAnimatedAlbumArt, SnapshotCoverForTransition, DrawArtworkOrPlaceholder, and TaskbarPopoutWindow, and cleared _currentCoverSource in TrimIdleCaches.
- **Secondary Runtime & Log-Spam Fixes:**
  - App.xaml.cs: Added AppDomain.CurrentDomain.UnhandledException and TaskScheduler.UnobservedTaskException (SetObserved()) logging, and removed blocking modal MessageBox.Show from OnDispatcherUnhandledException.
  - Services/ClipboardHistoryService.cs: Added SkiaSharp PNG re-encode fallback (TryDecodeClipboardBitmap) when WPF BitmapImage throws NotSupportedException (0x88982F50) on non-WIC clipboard images.
  - Windowing/NotchWindow.cs: Guarded degenerate/empty bounds in UpdateInputRegion and suppressed zero-error SetWindowRgn failed (Win32 error 0) log floods.
  - Services/GlobalHotkeyService.cs: Deduplicated repeated identical RegisterHotKey failure log entries (_loggedFailedKeys).
  - Services/WebDrawerService.cs: Ignored expected close/cancellation exceptions (OperationCanceledException, ObjectDisposedException,  x80004004) during WebView2 popup initialization.
- **Verification:** dotnet build MyNotch.csproj -c Debug passed (  Warning(s), 0 Error(s)), targeted regression checks passed across all fixed paths, and live MyNotch.exe launch stayed running cleanly.
## 2026-12-21 (Follow-up) — Pro Minimalist Gaming Bar, MPO/DirectFlip Protection & Telemetry Offload
- **Hardware-Grade Minimalist Gaming Bar UI & Surface Texture Sync (Rendering/NotchRenderer.cs, UI/SettingsWindow.xaml):**
  - Replaced hardcoded offsets and multi-series area-fill zig-zag sparklines with a compact 27px measured fixed-budget hardware HUD (11px Notch radius / 13.5px Island capsule radius, hairline 1px dividers, tabular numerals, monochrome restraint with semantic thermal/hitch accents only).
  - Baked physical-DPI surface textures (_cachedGameStripShell SKImage keyed by theme preset, colors, geometry, mode, and DPI) including Acrylic grain, frozen CandyGlass iridescence, Rose/Sakura/Lavender/Peach accents, PureWhite, and specular DrawGlassRim highlight with lifted translucent alpha floors so every theme looks crisp without HostBackdropBrush.
  - Updated NumbersOnly mode to true transparent floating telemetry using a cached tight drop shadow (_gameNumbersShadow) with zero background pill/border.
  - Added Frametime (ms) / 1% Low hitch indicator, sleek 3px micro load bars + RAM ring, and zero-overhead conditional Mic Muted & REC m:ss badges.
- **Zero-Frame-Drop Performance & Strict Gameplay Non-Disturbance (Windowing/NotchWindow.cs, Services/FullscreenMonitorService.cs):**
  - Disabled CompositionGlassHost (HostBackdropBrush), DxgiOpticalBackdropService, and TIMER_PROGRESS (including 60Hz Rose/Sakura/Lavender/Peach ambience & background music visualizers) whenever IsGameStripActive to preserve Windows hardware MPO / DirectFlip frame pacing.
  - Enabled dual click-through (WS_EX_TRANSPARENT + WM_NCHITTEST -> HTTRANSPARENT), suppressed IsAlertBannerActive desktop banners over fullscreen games, synced Notch top-bezel mode (TopMargin == 0) vs floating Island mode, and throttled fullscreen Z-order verification from 80 ms to foreground transitions + 2.5 s fallback (FullscreenMonitorService).
- **Lock-Free ETW FPS/1%-Low & Off-UI-Thread Telemetry (Services/FpsMonitorService.cs, Services/SystemStatusService.cs, Models/SystemStatus.cs):**
  - Replaced locked ETW PID map with lock-free 1024-slot QPC timestamp rings (AnalyzeRing), UWP ApplicationFrameHost CoreWindow child PID resolution, and zero-alloc 1% Low FPS + median FrameTimeMs calculation.
  - Moved SystemStatusService sampling off the WPF UI thread onto a 1 Hz background PeriodicTimer loop, cached NetworkInterface enumeration on NetworkAddressChanged, added NVML 
vmlDeviceGetMemoryInfo VRAM reporting, and added a throttled 2 s native pdh.dll (\GPU Engine(*engtype_3D)\Utilization Percentage) fallback for AMD/Intel GPUs.
- **Verification:** dotnet build MyNotch.csproj -c Debug --no-restore succeeded (  Warning(s), 0 Error(s)), and the verification suite confirmed ETW FPS/1%-low/frametime calculation, NVML VRAM (1.7G), baked NotchRenderer shell across all 10 built-in themes x Notch/Island x Glass/NumbersOnly, and NotchWindow MPO/click-through/timer/banner suppression invariants.
## 2026-12-21 (Follow-up 2) — Phone QR Scan Reliability & Multi-Profile Firewall Detection
- **ISO Quiet Zone & Corner Margin Fix (Rendering/QrCodeEncoder.cs, Windowing/PhoneQrPopoverWindow.cs, Rendering/NotchRenderer.Modules.cs):**
  - Updated Shelf (PhoneQrPopoverWindow) and Deck (NotchRenderer.Modules.cs) QR rendering to a 4-module white quiet zone (quietZone: 4) and clamped rounded white corners inside (quietZone - 0.5f) * modLogical so camera scanners read reliably at angles and distances without rounded corners clipping near finder squares.
- **Rotation Grace Window & Refresh (Services/PcDeckService.cs):**
  - Added a 60-second _prevPairCode grace window across automatic RefreshPairingCode() rotations while ShowQr is open, plus triggered ScheduleLanIpRefresh() whenever ToggleQr() turns QR on.
- **Accurate Private + Public Firewall Detection (Services/NetworkFirewallHelper.cs):**
  - Fixed IsInboundBlockedForCurrentApp() to inspect all active profiles (Domain, Private, Public) and detect both explicit inbound Block rules and missing inbound Allow rules when DefaultInboundAction is Block (such as dist\MyNotch.exe allowed only on Public while Wi-Fi is Private).
- **Verification:** dotnet build MyNotch.csproj -c Debug --no-restore passed (  Warning(s), 0 Error(s)), end-to-end PcDeckService /p/<code> + POST /pair-request + Allow pairing succeeded across code rotation, NetworkFirewallHelper accurately flagged un-allowed active profiles, and OpenCV decoded both qr_pop.png and qr_deck.png.
## 2026-12-21 (Follow-up 3) — Obfuscation-Safe Firewall Detection & One-Click UAC Allow
- **Removed dynamic COM Binder Risk (Services/NetworkFirewallHelper.cs):** Replaced C# dynamic COM property access (HNetCfg.FwPolicy2) with explicit Type.InvokeMember reflection so Obfuscar + SingleFile Release never skips firewall detection.
- **One-Click UAC Firewall Rule (Services/NetworkFirewallHelper.cs, Services/PcDeckService.cs, App.xaml.cs):** Updated "Firewall blocks Wi-Fi · Allow" in Shelf & PC Deck to request standard UAC consent (
etsh advfirewall firewall add rule name="MyNotch Wi-Fi" dir=in action=allow profile=private,public program="<exe>", falling back to Defender Firewall Control Panel if UAC is declined) and call PcDeckService.RecheckFirewall() to clear the banner immediately.
## 2026-12-21 (Follow-up 4) — Resilient Port Binding, Cross-Tab QR Fix & Auto UAC Firewall Remediation
- **Resilient Listener & Timeouts (Services/PcDeckService.cs):** Added BindResilientListener() (47821..47832 -> 18421..18432 -> OS port  ) to bypass Hyper-V/WSL excluded port ranges, raised HTTP client timeouts (10s receive / 60s send, 180s upload) with explicit FlushAsync, and gave gatewayed real Wi-Fi/Ethernet NICs stronger ResolveLocalLanIpv4() priority.
- **Cross-Tab QR State Fix (Services/PcDeckService.cs, App.xaml.cs):** Added idempotent EnsureQrOpen() and switched ShelfSendToPhoneRequested to HideQr() / EnsureQrOpen() so switching between Deck and Shelf never inverts QR visibility.
- **Clean Rule Reset & Once-Per-Session Auto-UAC (Services/NetworkFirewallHelper.cs, Services/PcDeckService.cs):** Added explicit inbound Block rule precedence detection, elevated UAC rule cleanup + single MyNotch Wi-Fi Private,Public,Domain TCP allow creation, and automatic one-time UAC remediation (MaybeAutoFixFirewallOnce()) when a blocked active profile is detected.
- **Verification:** dotnet build MyNotch.csproj -c Debug --no-restore passed (  Warning(s), 0 Error(s)) and VerifyFixes verified EnsureQrOpen, HideQr, BindResilientListener, and authenticated phone HTTP pairing end-to-end.
## Changelog (2026-12-22) - Final Optimization Pass & Direct Shelf Push to Connected Phone
- **Shelf Direct Phone Push (App.xaml.cs, PcDeckService.cs, FileShelfService.cs, NotchRenderer.Modules.cs):** Clicking \Send to phone\ on Shelf now checks `HasConnectedClients` first: if a phone is already connected, it skips the QR popover and directly broadcasts a `shelf_push` WebSocket event (switching the Phone UI to Files, highlighting incoming items, triggering download, and adding a \Save all\ fallback) with a 3.5s transient Shelf notice; if no phone is connected, it opens the pairing QR popover as before.
- **CPU, Timer & Resource Optimizations (TaskbarAppService.cs, AgentsLoopbackService.cs, CallsPrivacyService.cs, NotificationReminderService.cs, NotchWindow.cs, NotchRenderer.cs, NotchRenderer.Modules.cs):** Deferred `TaskbarAppService` Start Menu scan & 450ms polling until floating taskbar is enabled (with `Interlocked` concurrency guard), gated `AgentsLoopbackService` poll timer + `FileSystemWatcher` when disabled with lock-safe event offset reads, cached `_captureFriendlyName` and moved camera `SKImage` retirement to background UI dispatch with `Handle != 0` guards, added bounded 5-minute negative icon lookup cache in `NotificationReminderService`, paused `NotchWindow` progress/recording timers when hidden or session-locked, and invalidated cached game-strip/monitor state on resize/DPI changes.

## Changelog (2026-12-22) - Neon-Approved Zero-Lag UI & Renderer Pass
- **Zero-Allocation Skia Hot Path & Dirty-Rect Clear (NotchRenderer.cs):** Preallocated reusable uniform, child, stop, and rim color buffers for `LiquidGlassOpticalEffect`, `CandyGlassIridescentEffect`, and `DrawGlassRim`; added unioned physical dirty-rect clearing (`_prevClearPhysBounds` with generous bleed, full clear on resize/theme/mode transitions).
- **Off-Thread Privacy & Window Scanning (CallsPrivacyService.cs, TaskbarAppService.cs):** Split `PublishMeterOnly` / `PublishCameraFrameOnly` fast paths away from Registry and COM audio session enumeration; moved `SchedulePrivacyScan` (with thread-local COM objects) and `TaskbarAppService.RunBackgroundRefresh` (`SendMessageTimeout` + `EnumWindows`) onto guarded `Task.Run` workers with thread-safe `_iconCacheLock`.
- **Non-Blocking Drop & Persistence (FileShelfService.cs, NotificationReminderService.cs):** Switched `FileShelfService.AddPaths` to instant metadata add + `SemaphoreSlim(2, 2)` background thumbnail decoding (with deleted-item disposal guard) and atomic `.tmp` JSON writes on background tasks for both Shelf and Reminders.

## Release v1.2.0 (2026-12-22)
- Bumped version to `1.2.0` in `MyNotch.csproj` and added GitHub Releases download links in `README.md`.
- Final verified single-file ReadyToRun + Obfuscar build published with SHA-256 verification and `MyNotch.zip` package.

## Release v1.2.1 (2026-12-22) - Live ETW FPS / Frametime Fix
- **Root Cause Fix (FpsMonitorService.cs):** Added `PROCESS_TRACE_MODE_RAW_TIMESTAMP` (`0x00001000`) to `OpenTraceW` so Windows `ProcessTrace` keeps raw QPC `EVENT_HEADER.TimeStamp` values matching `Stopwatch.GetTimestamp()` instead of converting to UTC `FILETIME` (which previously caused `AnalyzeRing` to reject live DXGI `Present` events from Roblox and other games). Anchored the `1.15s` averaging window to the newest captured frame with `2.40s` stale timeout and FileTime guard so the 1s ETW buffer flush cycle never drops FPS readings to `--`.

## Update v1.2.1 (2026-12-22) - Synced Game Bar Notifications & Reminders
- **Game Bar Alert Drawer (NotchWindow.cs, NotchRenderer.cs):** Added `IsGameBarAlertActive` and `DrawGameStripNotificationRow(...)` so mirrored Windows notifications, OTP verification badges (auto-copied), and due reminders render seamlessly inside a smooth 27px -> 54px expansion beneath the live telemetry strip—synced across all 10 surface themes (GetOrBuildGameStripShell), `Custom` themes, and `NumbersOnly` (with a fade-in dark readable backing during active alerts). Preserves `WS_EX_TRANSPARENT` click-through, disabled `CompositionGlassHost`, and zero DXGI/DComp overhead so fullscreen games never lose focus or frames.

## Update v1.2.1 (2026-12-22) - Neon-Approved Game Bar Toast Card Redesign
- **Clean Dynamic Island Toast Replacement (NotchWindow.cs, NotchRenderer.cs):** Replaced the cramped 54px two-row divider layout with Neon's clean single-purpose 344x60 Island / 348x62 Notch (360x60 / 364x62 OTP) toast card featuring smooth telemetry crossfade, concentric 34x34 squircle app icon (9px radius), 2-line typographic hierarchy (Title · App + Body + borderless right-aligned FPS), hero OTP pill, amber Reminder squircle, and a sleek matte obsidian glass capsule for `NumbersOnly` mode.

## Update v1.2.1 (2026-12-22) - Todo Done Animation & Smooth Open/Close/Expand Optimizations
- **Todo Done Celebration Animation (NotchFeatureModels.cs, NotchWindow.cs, NotchRenderer.cs):** Added CompletingReminder 620ms multi-stage animation across WidgetKind.Todo, the compact dashboard card, and Notifications reminder rows: micro-spring emerald circle pop (DrawTodoCheckCircleAndEffects), concentric ripple + 5 radial sparkle burst dots, progressively trimmed white vector checkmark, left-to-right emerald strikethrough wipe + title fade (DrawTodoStrikethroughTitle), and smooth slide-up exit, plus a crisp vector checkmark path on idle reminder chips.
- **Silky Open/Close/Expand Animation & Final Polish (NotchWindow.cs, NotchRenderer.cs, CompositionGlassHost.cs):** Deferred initial opening DXGI optical capture (deferCapture: _isExpanded) so Frame 1 never stalls on screen capture; cached monitor bounds out of 60-240Hz spring ticks; smoothed collapsed-to-expanded crossfade &  .95 -> 1.00 cubic ease-out bloom; skipped mid-transition software drop-shadow blur layers; and added dirty-rect mask clearing + cached blur scalar updates in CompositionGlassHost.
