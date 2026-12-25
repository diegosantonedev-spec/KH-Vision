# Changelog

All notable changes to **KHvision** are documented in this file.
Versioning follows [Semantic Versioning 2.0.0](https://semver.org/).

---

## [0.7.0-beta] - 2026-12-25

### Added

#### Full EN/IT Localization (`I18N-A` + `I18N-B`)
- **English default + Italian** localization powered by `.NET` `.resx` resources (`Strings.resx` / `Strings.it.resx`, 100% EN/IT key and placeholder parity) persisted in `AppSettings.UiLanguage`.
- **Live language switching without restart** via `{loc:T Key}` XAML bindings and `LocalizationService.LanguageChanged` across the entire desktop UI (`MainWindow`, `SettingsWindow`, `StageMonitorWindow`, `OutputWindow`, `MonitorIdentifyOverlayWindow`, `CueDockView`, all dialogs and ViewModels), Core display models, connectors (`HttpKhTimerConnector`, `NpointUpdateCheckService`), and the offline mobile Web-Remote (with manual `EN/IT` toggle).

#### Offline Live Captions (`Step 8A` → `8C.5`)
- **Crash-Proof Isolated Worker Architecture (`KHvision.CaptionsWorker`):** Out-of-process Whisper inference over a local binary Named Pipe with parent-PID watchdog, `BelowNormal` priority, automatic restart backoff (`1s` / `3s` / `6s`), and clean `DisposeAsync` shutdown without zombie processes.
- **Vulkan GPU Acceleration & Sub-Second Tuning:** Bundled `Whisper.net.Runtime.Vulkan` (`1.9.6`) with `FlashAttention` and automatic fallback to CPU (`AutoGpuFallbackCpu` default + `CpuOnly` safe mode), tuned for sub-second latency (`AudioContextSize = 512`, `MaxTokensPerSegment = 64`, Greedy `BestOf = 1`, EN/IT anti-hallucination filter, boundary overlap deduplication, and moving-average partial throttling).
- **Broadcast Audio Capture & Conditioning:** Zero-alloc lock-free WASAPI `ProgramPreBgm` audio tap (captured prior to BGM mixing) plus alternative dedicated WASAPI input device capture, 85 Hz 2nd-order Butterworth high-pass filter, per-chunk AGC (`+20 dB` toward `-12 dBFS`) with `-1 dBFS` soft limiter, calibrated hysteresis VAD, and on-demand 10 s 16 kHz mono diagnostic WAV recording (`Save 10s WAV`).
- **Video Look-Ahead Pre-Render & 0 ms Sidecar `.srt` Sync:** Audio-only streaming extraction via FFmpeg 8.1 (`libswresample` 16 kHz mono) in 11 s sliding windows (500 ms overlap, bounded memory), strict target activation limited to `PGM`, `PVW`, and `STANDBY` (never scanning the full Deck), RAM LRU cap (max 3 tracks), atomic `.srt` disk cache (`%LocalAppData%\KHvision\cache\captions\`), automatic hybrid 0 ms ↔ Live switching, and explicit status badges across Deck tiles (`CC · SRT`, `CC · READY`, `CC XX%`, `CC · ERR`), Cue List (`SRT`, `CC ✓`, `CC XX%`, `CC !`), and the responsive `CAPTIONS` tab.
- **`Videos Only` Operating Mode:** Zero live audio capture, worker kept off at rest (0% CPU/GPU for `.srt` sidecars and disk-cached videos), on-demand worker startup for uncached videos in `PGM`/`PVW`/`STANDBY`, deterministic auto-shutdown after 15 s of inactivity, and preservation of ready tracks, badges, `IsOnAir`, and 0 ms sync across runtime audio-source or inference-engine changes.
- **Dedicated Direct3D 11 GPU Layer & Live Controls:** Hardware caption overlay composed in `PGM -> PiP -> DSK -> Timer -> Captions -> FTB` order with `AutoAvoidLowerThird`, responsive `CAPTIONS` console tab, `CAPTIONS ON AIR` and `PANIC CLEAR / RESUME` always operational in `SAFE LOCK`, online Model Manager (streaming download + SHA-256 verification) and offline USB `.bin` import in `Settings > Captions`, `CueEngine` (`CC`) per-cue control, and conditional `StageMonitorWindow` caption strip.
- *Architectural note:* Public QR audience caption distribution (`Step 8D`) is intentionally deferred; `ICaptionBroadcastSink` and `CaptionStabilizer.BroadcastEventEmitted` remain wired for future LAN sinks.

#### Cue-Driven Show Engine (`Step 7A` → `7C`)
- Deterministic partial-state `ShowCueEngine` integrated into `.khv` project files (`ShowCueSheet`), collapsible `CueDockView` (`SCALETTA`) with `Capture PGM`, live Inspector, `SPACE` `GO` shortcut, `AutoFollow` pre-roll with `HOLD AUTO` (active in `SAFE LOCK`), FFmpeg media progress sync (`HoldLastFrame`), conditional `StageMonitorWindow` Cue Strip, and offline Web-Remote `SCALETTA` tab (`/api/cues/state`, `/api/cues/go`, `/api/cues/hold-auto`).

### Changed & Packaging
- **Release Packaging (`scripts/build-installer.ps1` & `installer/KHvision.iss`):** Self-contained `win-x64` staging of `captions-worker/` with `KHvision.CaptionsWorker.exe`, managed assemblies, and **Windows x64** runtimes only (`runtimes/win-x64/` CPU + `runtimes/vulkan/win-x64/` Vulkan; zero Linux/macOS/CUDA/Metal files) in both the Portable ZIP and Inno Setup 6 installer.
- **Clean In-Place Upgrade:** Seamless upgrade over `0.6.0-beta` with automatic cleanup of `{app}\captions-worker` and `{app}\native\ffmpeg\*.dll`, preserving `%AppData%\KHvision`, `%LocalAppData%\KHvision\logs\`, `%LocalAppData%\KHvision\models\captions\`, and `%LocalAppData%\KHvision\cache\captions\`.

---

## [0.6.0-beta] - 2026-12-22

### Added
- **Update Checker & Scheduled Operational Notices:** Non-blocking startup manifest check (`npoint.io`), SemVer 2.0 comparison, mandatory `min_version` enforcement with live-emergency bypass, persistent Top Bar update/notice badges, and `Settings` update controls.
- **Packaging & `.khv` File Association:** Proprietary `.khv` project extension (backward-compatible with `.khv.json`), double-click launch support, portable `.zip` and Inno Setup 6 Windows installer (`scripts/build-installer.ps1` + `installer/KHvision.iss`).
- **Pro Broadcast UI/UX & Anti-Freeze Hardening:** Non-blocking DXGI output attach/resize/detach, off-thread WASAPI/network/settings I/O, shared `BrandAssetCache`, custom Dark Matte controls, `Shift + ESC` safe exit, and visual `Identify Monitors` overlay.
- **LAN Web-Remote & Tally Light (`M4B`), Hardware PiP / LIS & Stage Monitor (`M4A`), BGM Bus & DSK Presets (`M3`), Centralized Settings (`M2`), and HTTP KH Timer Connector (`M1`).**

---

## [0.5.0-beta] - 2026-12-18

- Persistent `.khv.json` projects with missing-media relink, reconnectable `OFFLINE` WGC/Camera slots, rotating file logger, HDMI/DXGI watchdog recovery, and `DiagnosticsWindow`.

## [0.4.0-alpha] - 2026-12-18

- Dynamic sources: static images (`StbImageSharp`), FFmpeg 8.1 media playback with lip-sync, zero-copy WGC window capture, and Media Foundation camera/HDMI capture.

## [0.3.0-alpha] - 2026-12-18

- 48 kHz 32-bit IEEE Float WASAPI audio mixer (`PGM`/`CUE`), logarithmic faders, AFV, Master Safety Limiter, and real-time VU metering.

## [0.2.0-alpha] - 2026-12-18

- Direct3D 11 GPU compositor (`Vortice`), HLSL aspect-fit shaders, `SAFE SLATE` / `TEST BARS`, zero-copy SwapChain output, and `640x360` ping-pong previews.
