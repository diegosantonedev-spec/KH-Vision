<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/branding/logo_white.png">
    <source media="(prefers-color-scheme: light)" srcset="assets/branding/logo.png">
    <img alt="KHvision" src="assets/branding/logo.png" width="260">
  </picture>
</p>

<p align="center">
  <strong>Low-latency Windows live A/V switcher built with .NET 10, Direct3D 11, WASAPI and FFmpeg 8.1</strong>
</p>

<p align="center">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?style=flat">
  <img alt="Windows x64" src="https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat">
  <img alt="Direct3D 11" src="https://img.shields.io/badge/Graphics-Direct3D%2011-107C10?style=flat">
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/License-MIT-blue?style=flat"></a>
  <a href="docs/ROADMAP.md"><img alt="Status: Beta" src="https://img.shields.io/badge/Status-Beta-D97706?style=flat"></a>
</p>

---

## Overview

**KHvision** is a standalone broadcast-style live video and audio switcher designed for Windows multi-monitor live events. It implements a classic **PVW -> CUT / FADE -> PGM** workflow with hardware-accelerated Direct3D 11 compositing, a 48 kHz floating-point WASAPI audio mixer, emergency **FTB** (Fade to Black), and **SAFE LOCK** (`Ctrl+L`) operator protection—packaged as a self-contained desktop application with zero cloud dependencies.

Operators looking to run KHvision without compiling from source can download the Windows installer (`KHvision-Setup-<version>-win-x64.exe`) or portable archive (`KHvision-<version>-portable-win-x64.zip`) from the [Releases](https://github.com/diegosantonedev-spec/KH-Vision/releases) page.

---

## Key Features

### Video Compositing & Live Output
- **Direct3D 11 GPU Compositor:** Dedicated render thread supporting `1920x1080` and `1280x720` canvases with hot-switchable `50 Hz (PAL)` / `60 Hz (NTSC)` frame pacing (automatic WARP fallback if no hardware adapter is available).
- **Zero-Copy Fullscreen Output:** `IDXGISwapChain1` (`FlipDiscard`, VSync) dedicated output window with `Shift + ESC` safe exit, visual monitor identification, and 1.5 s HDMI/EDID + `DXGI_ERROR_DEVICE_REMOVED` watchdog recovery.
- **Non-Blocking Preview Pipeline:** `640x360` PVW/PGM readback via true ping-pong `Staging` textures using `MapFlags.DoNotWait`, paired with atomic Drop-if-Busy UI dispatch so slow UI frames never stall the compositor.
- **Hardware PiP / LIS Layer:** Real-time GPU Picture-in-Picture composed between `PGM` and `DSK` with aspect-preserving UV crop shader, quick aspect presets (`16:9`, `LIS Vertical`, `1:1`), configurable border (`0–4 px`), independent fade, and safe auto-off on source removal or signal loss.
- **Hardware Downstream Keyer (DSK):** Premultiplied-alpha GPU overlay (`LowerThird`, `NoticeBanner`, `EventLogo`) independent of `CUT`/`FADE` transitions, dirty-only texture upload, and preset playlist support.
- **Stage Monitor (Confidence Output):** Dedicated borderless second display showing live clock, semantic KH Timer countdown, and throttled `PGM` preview sharing the existing compositor readback (zero extra GPU copy), with automatic display-conflict blocking against `OUTPUT LIVE`.

### Inputs & Media Playback
- **FFmpeg 8.1 Media Player & BGM Bus:** Dynamically loaded LGPL FFmpeg 8.1 libraries with decoupled decode threads, triple-buffered video handoff, lip-sync, transport controls, and a dedicated **BGM / Audio Player** (`MP3`, `WAV`, `AAC`, `FLAC`) with click-free fade-in/out, `PFL/CUE` pre-listening, and `Follow FTB`.
- **Zero-Copy Window Capture (WGC):** Native `Windows.Graphics.Capture` (`CreateFreeThreaded`) keeping captured frames on the GPU, excluding KHvision's own windows, holding the last valid frame when minimized, and falling back safely to `SAFE SLATE` when closed.
- **Camera & HDMI Capture (Media Foundation):** `MediaFrameReader` (`Bgra8` real-time double-buffered zero-alloc) with GPU horizontal flip, optional WASAPI audio capture feed, and 3.5 s signal-loss watchdog.
- **Static Images & Built-in System Sources:** `StbImageSharp` PNG/JPEG/BMP loader alongside non-removable `SAFE SLATE` and `TEST BARS` system sources for guaranteed failover.

### Broadcast Audio Mixer (WASAPI)
- **48 kHz 32-bit IEEE Float Engine:** Independent `PGM Master` and `PVW Cue` WASAPI shared-mode outputs with automatic resampling.
- **Broadcast Dynamics & Control:** Logarithmic fader curve (`0.75 = 0 dB`, `1.0 = +6 dB`) with 10 ms click-free ramping, per-source live Gain/Trim (`-24.0` to `+12.0 dB`), frame-synchronized **AFV** (Audio-Follow-Video), crossfade and `FTB`, real-time RMS/Peak/Hold/Clip VU meters, and a configurable **Master Safety Limiter** (default `-1.0 dBFS`, selectable `-0.5` / `-1.0` / `-2.0` / `-3.0 dBFS`).

### Remote Control, Timer & Show Persistence
- **LAN Web-Remote & Tally Light:** Embedded HTTP/1.1 micro-server on `TcpListener` requiring **zero administrator privileges** (no `netsh urlacl`). Secured with a 6-digit PIN, QR code pairing (`/pair?t=...`), in-memory 256-bit session and CSRF tokens, constant-time verification, and per-IP rate limiting. Serves a 100% offline mobile-first web app with fullscreen cameraman **TALLY** (Wake Lock API) and read-only-by-default touch **REGIA**.
- **Optional KH Timer Integration:** Local HTTP+PIN / QR connector (`HttpKhTimerConnector`) with in-memory session cookies, adaptive `ETag` polling, 250 ms local countdown interpolation, and one-click DSK preset import from `/api/program`.
- **Event Projects (`.khv`) & Diagnostics:** Atomic UTF-8 JSON `.khv` project files (full `.khv.json` backward compatibility and Windows Explorer file association), relative-to-absolute path resolution, single/batch missing-media relink, `OFFLINE` reconnectable placeholders for WGC/Camera inputs, machine settings isolated in `%AppData%\KHvision\settings.json`, and non-blocking rotating logs in `%LocalAppData%\KHvision\logs\`.

---

## Screenshots

| Main Live Console | Stage / Confidence Monitor |
| :---: | :---: |
| ![KHvision Main Console](docs/screenshots/main-console.png) | ![KHvision Stage Monitor](docs/screenshots/stage-monitor.png) |

---

## Architecture

KHvision enforces a strict 3-layer dependency hierarchy with clean separation between domain contracts, native hardware engines, and desktop UI:

```text
+------------------------------------------------------------------------+
|  KHvision.App  (net10.0-windows10.0.22621.0)                           |
|  Avalonia UI 11 · CommunityToolkit.Mvvm · QRCoder                      |
|  MainWindow, OutputWindow (D3D11SwapChainHost), StageMonitorWindow,    |
|  SettingsWindow, DiagnosticsWindow, BroadcastVideoSurface, VU Meters   |
+-----------------------------------+------------------------------------+
                                    | depends on
                                    v
+------------------------------------------------------------------------+
|  KHvision.Engine  (net10.0-windows10.0.22621.0 — zero Avalonia refs)   |
|  - Video:  D3D11VideoCompositor (Vortice), HLSL shaders, FFmpeg 8.1,   |
|            WGC zero-copy, Media Foundation cameras, GDI+ DSK renderer  |
|  - Audio:  WasapiAudioEngine (NAudio), BroadcastBusSampleProvider,     |
|            MasterSafetyLimiter, FFmpegAudioOnlySource (BGM)            |
|  - Net/IO: LanWebRemoteServer (TcpListener), HttpKhTimerConnector,     |
|            JsonProjectService (.khv), JsonAppSettingsService, Logger   |
+-----------------------------------+------------------------------------+
                                    | depends on
                                    v
+------------------------------------------------------------------------+
|  KHvision.Core  (net10.0 — zero UI, OS, or hardware dependencies)      |
|  Immutable models, state snapshots, enums, and engine interfaces       |
+------------------------------------------------------------------------+
```

### Key Engineering Decisions
- **Thread Isolation & Anti-Freeze UI:** Rendering runs on a dedicated Direct3D 11 compositor thread, audio mixing runs on WASAPI callback threads, and Avalonia's UI thread never blocks on hardware or I/O. DXGI swap-chain attach/resize/detach operations are enqueued atomically (`< 1 ms` UI return), while WASAPI device enumeration/switching, network interface inspection, and atomic `settings.json` writes run off-thread.
- **Zero-Copy & Lock-Free Hot Paths:** Window capture (`WGC`) shares textures directly in VRAM; `FFmpegMediaSource` uses an O(1) triple-buffer swap so `libswscale` and D3D11 `Map`/`Unmap` never contend; preview readbacks use `MapFlags.DoNotWait` to skip busy ticks instead of stalling the 50/60 Hz output clock.
- **Zero-Privilege LAN Web-Remote:** Built directly over `TcpListener` instead of `HttpListener` so operators can run Web-Remote and Tally Lights from standard user accounts without UAC prompts or URL ACL reservations. Live state is published via pre-serialized `Volatile.Write` snapshots with zero lock contention against D3D11 or WASAPI.

---

## Build from Source & Packaging

### Prerequisites
- **OS:** Windows 10 (build 19041+) or Windows 11 (`x64`)
- **GPU:** Direct3D 11 compatible GPU (software WARP fallback supported for testing)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Optional (for `.exe` installer):** [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### 1. Clone & Fetch FFmpeg 8.1 Runtime DLLs

FFmpeg binaries are intentionally excluded from Git. Download the 5 unmodified FFmpeg 8.1 LGPL shared libraries into `native/ffmpeg/`:

```powershell
git clone https://github.com/diegosantonedev-spec/KH-Vision.git
cd KH-Vision
.\scripts\setup-ffmpeg.ps1
```

### 2. Build & Run

```powershell
dotnet build
dotnet run --project src/KHvision.App/KHvision.App.csproj
```

### 3. Package Portable ZIP & Windows Installer

```powershell
.\scripts\build-installer.ps1
```

The script reads `<Version>` from `Directory.Build.props`, verifies all 5 FFmpeg 8.1 DLLs, publishes a self-contained `win-x64` Release build, and outputs the following artifacts into `dist/<version>/`:
- `KHvision-<version>-portable-win-x64.zip` — portable archive ready to extract and run
- `KHvision-Setup-<version>-win-x64.exe` — Windows installer with `.khv` file association (generated automatically if Inno Setup 6 `ISCC.exe` is installed)
- `SHA256SUMS.txt` — SHA-256 checksums for all generated artifacts

---

## Documentation & Contributing

- [Roadmap](docs/ROADMAP.md) — completed milestones and beta hardening progress
- [Contributing Guide](CONTRIBUTING.md) — branching workflow, build rules, and code guidelines
- [Third-Party Notices](THIRD_PARTY_NOTICES.md) — NuGet dependency inventory and FFmpeg LGPL v2.1+ compliance details
- [License](LICENSE) — MIT License

---

*Disclaimer: KHvision is an independent open-source software project and is not affiliated with, endorsed by, or officially sponsored by any religious or commercial organization.*
