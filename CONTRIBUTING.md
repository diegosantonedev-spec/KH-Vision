# Contributing to KHvision

Thank you for your interest in contributing to KHvision. The project targets live event reliability on Windows, so every change is reviewed for determinism, thread safety, and low overhead.

---

## Development Setup

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows 10/11 (`x64`).
2. Fetch the required FFmpeg 8.1 LGPL runtime libraries (excluded from Git):
   ```powershell
   .\scripts\setup-ffmpeg.ps1
   ```
3. Verify the solution compiles cleanly:
   ```powershell
   dotnet build
   ```

---

## Branching & Pull Request Workflow

1. Fork the repository and create a focused branch from `main` (for example `fix/audio-relink-race` or `feat/dsk-alignment`).
2. Keep pull requests small, cohesive, and scoped to a single bug fix or well-defined enhancement.
3. Verify before opening a PR:
   - **`dotnet build` must succeed with 0 errors and 0 warnings.**
   - Test on real Windows hardware when touching Direct3D 11, WASAPI, WGC, Media Foundation, or multi-monitor windowing.
   - **Never modify `Directory.Build.props` in a pull request.** Application versioning (`<Version>`) is managed exclusively by the maintainer during release preparation.

---

## Architecture & Code Guidelines

- **Respect the 3-layer dependency boundary:**
  - `KHvision.Core` (`net10.0`): models, enums, interfaces only — zero UI or OS/hardware dependencies.
  - `KHvision.Engine` (`net10.0-windows10.0.22621.0`): video, audio, capture, networking, persistence, and logging — zero Avalonia references.
  - `KHvision.App` (`net10.0-windows10.0.22621.0`): Avalonia views, MVVM ViewModels, and custom controls.
- **Keep the Avalonia UI thread non-blocking:** Never run DXGI swap-chain waits, WASAPI device enumeration/switching, network interface lookups, or disk writes synchronously on the UI thread.
- **Deterministic resource cleanup:** Explicitly dispose COM, D3D11, DXGI, FFmpeg, WGC, Media Foundation, and WASAPI resources on their owning threads to prevent VRAM, GDI, or handle leaks during multi-hour sessions.
- **C# style:** Follow existing project conventions (nullable reference types enabled, implicit usings, clear naming, minimal allocations on hot video/audio paths).
- **No unapproved dependencies:** Discuss any new NuGet package or native binary in an issue before introducing it. Any added dependency must have a license compatible with MIT / LGPL v2.1+ and be documented in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

---

## License

By contributing to KHvision, you agree that your contributions will be licensed under the [MIT License](LICENSE).
