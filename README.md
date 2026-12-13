# TRCC Mini

**Version 0.6.6.6 · The 666 Edition**

[![Download Windows x64 ZIP](https://img.shields.io/badge/Download-Windows%20x64%20ZIP-1769A8?style=for-the-badge)](https://github.com/dazecke/trcc-mini/releases/download/v0.6.6.6/TRCC-Mini-0.6.6.6-win-x64.zip)

[Release notes and files](https://github.com/dazecke/trcc-mini/releases/tag/v0.6.6.6) · [SHA-256 checksum](https://github.com/dazecke/trcc-mini/releases/download/v0.6.6.6/SHA256SUMS.txt)

TRCC Mini is a lightweight Windows utility for the LCD on the **Thermalright Peerless Assassin 120 Vision MAX**. It plays images, GIFs, and short videos with customizable overlays and keeps background work to a minimum.

The entire project was developed with **OpenAI Codex**, under human direction and with hands-on testing. The engineering approach takes inspiration from John Carmack’s philosophy of eliminating unnecessary work. TRCC Mini prepares media at import, reuses compressed image data during playback, and updates only the JPEG regions affected by a changing overlay.

## Quick installation

1. Download `TRCC-Mini-0.6.6.6-win-x64.zip` using the button above.
2. Extract the ZIP and keep the extracted files together.
3. Exit the original Thermalright TRCC software completely, including its tray process.
4. Run `TRCC-Mini.exe`.

TRCC Mini uses German when Windows’ display language is German and English otherwise. In Settings, choose **Automatic**, **Deutsch**, or **English** under **Language**. Exit TRCC Mini from the tray and start it again to apply the choice. The setting is stored per Windows user. It leaves profile names, saved overlay text, and regional formats intact. System-owned dialogs and messages can depend on the language packs installed in Windows.

## Screenshots

The localized 0.6.6.6 application is shown with the built-in Poster profile. German screenshots are also available for the [Media tab](docs/screenshots/media-tab-de.png) and the [Overlay editor](docs/screenshots/overlay-editor-de.png).

**Media tab** · Image adjustment, brightness, and starter profiles.

![TRCC Mini media tab showing the Poster profile, image settings, and profile cards](docs/screenshots/media-tab.png)

**Overlay editor** · The clock is selected in the LCD preview and the element list.

![TRCC Mini overlay editor with a selected clock and typography controls](docs/screenshots/overlay-editor.png)

## Features

- Display still images, animated GIFs, and short MP4 clips. Fit or fill the display and adjust image brightness.
- Arrange clocks, dates, text, icons, graphics, and live sensor readings in a visual overlay editor.
- Save complete layouts as profiles and choose from three built-in starter profiles.
- Start or stop the display from the system tray. Transmission follows the active, unlocked Windows session.
- Read available CPU, GPU, memory, storage, network, and system sensors. The optional Gigabyte sensor service exposes supported board readings.

## Hardware and requirements

- **Windows 11 x64** with .NET Framework 4.8 or later compatible in-place runtime.
- The only supported LCD is the **Thermalright Peerless Assassin 120 Vision MAX** with USB ID `87AD:70DB`, device revision `0407`, and the matching WinUSB interface. The display uses a 480 × 854 portrait layout.
- A compatible NVIDIA driver is required for NVML readings. Available sensors and optional board readings depend on the hardware and driver.

The application runs with the current user’s privileges. Administrator approval is required only for installing or removing the optional system-wide autostart entry or the optional Gigabyte sensor service. Neither is required for normal LCD operation.

To check the downloaded ZIP, compare the output below with the accompanying `SHA256SUMS.txt`.

```powershell
Get-FileHash .\TRCC-Mini-0.6.6.6-win-x64.zip -Algorithm SHA256
```

## Performance and limits

| Test | Result |
| --- | --- |
| **0.6.6.6**, synthetic H.264 clip at 480 × 854, 30 seconds, 900 frames, and five overlays | **85.73 MiB** peak accounted pipeline use, including both overlay generations and a 12 MiB scratch reserve. |
| **0.5.3**, five-minute hardware run with GIF playback and live overlays on a 16-logical-processor system | **0.0651%** mean process CPU, **3.125 s** accumulated CPU time, and **14.482** successful WinUSB frame writes per second. |

The first result measures the pipeline budget rather than total process memory. The second is a historical hardware measurement. Successful USB writes measure transfer throughput. The 900-frame test verified the renderer and JPEG data in software, with physical LCD verification still open for that clip.

- The prepared animation cache is limited to 64 MiB and the rendering pipeline to 96 MiB. Detailed media or large overlay areas can require a lower import frame rate.
- MP4 import supports up to 31 seconds, 100 MB, and 4K. It offers 5–30 FPS and ignores audio. H.264 and HEVC availability depends on the system’s Media Foundation decoders.
- Available sensor readings and actual transfer rates vary with hardware, drivers, media, and overlay frequency.

See the [release notes](RELEASE_NOTES.md) for the cache changes and test conditions.

## Build from source

Use Windows 11 x64, PowerShell, and [.NET SDK 10.0.116 x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). The SDK runs the build compiler. The application targets .NET Framework 4.8.

```powershell
.\setup-build.ps1
.\build.ps1
```

Setup downloads the pinned .NET Framework reference assemblies and LLVM-MinGW into `.build/` and checks each archive’s SHA-256. The build then runs offline, verifies the bundled TurboJPEG DLL, and builds the x64 application and its embedded native sensor service. To use an existing copy of the same LLVM-MinGW release, run `setup-build.ps1 -ReferenceOnly` and provide its `clang++.exe` via `build.ps1 -NativeCompiler`. Use `-OutputPath` to select an alternate EXE path.

The 0.6.6.6 Windows x64 executable has SHA-256 `005EE6754C3AF7B1FB2EF81F0E646A9D666A0E16D9BC70B9D3425CCF9D88CE11`.

## License and acknowledgments

TRCC Mini’s project code is licensed under the [GNU General Public License, version 3 only](LICENSE) (`GPL-3.0-only`). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and [licenses/](licenses/) for components with their own terms and the source and artwork provenance.

Thanks to OpenAI Codex for the implementation, the project’s hands-on tester for validating behavior on the physical LCD, and John Carmack for the engineering inspiration behind the project. Thanks also to the thermalright-trcc-linux contributors for documenting the USB protocol and to the libjpeg-turbo, IJG, and LLVM-MinGW contributors. [USB protocol reference](https://github.com/Lexonight1/thermalright-trcc-linux/blob/8f1bf4ecbb30414227048f2bcbf0060ac2cb7de6/doc/PROTOCOL_USBLCDNEW.md) · [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo/releases/tag/3.2.1) · [LLVM-MinGW](https://github.com/mstorsjo/llvm-mingw/releases/tag/20261117)

TRCC Mini is an independent project. It has no affiliation with Thermalright and has no endorsement from John Carmack or OpenAI. Hardware names identify compatibility. See [the naming and trademark review](TRADEMARKS.md).
