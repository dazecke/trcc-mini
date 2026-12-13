# The 666 Edition

**TRCC Mini 0.6.6.6 · Windows 11 x64 · GPL-3.0-only**

This release makes more room for overlays on long animations. Animated backgrounds, cached tiles, and overlay generations share identical data. Playback continues to send prepared JPEG packets.

## Changes in 0.6.6.6

- Overlay generations store entries for affected JPEG tiles. Byte-identical patches share their backing buffers across generations.
- MP4 and GIF backgrounds can share identical JPEG restart intervals across nearby frames. The BGR cache shares identical tiles and yields memory when overlays need it.
- The prepared media and profile formats remain compatible. The 64 MiB animation-cache limit and 96 MiB pipeline limit remain in place.

## Verified

A synthetic 30-second H.264 clip at 30 FPS was imported at Q85 with a clock, date, CPU and GPU load, and a static text overlay. The test accounted for **85.73 MiB** of peak pipeline use, including both overlay generations and scratch space. All 900 background JPEGs and timestamps matched 0.6.6.5 byte for byte. Of roughly 23 MiB of patch data in each generation, **22.23 MiB** were shared at the measured peak. The renderer published an edited overlay while keeping the previous frame valid for a reader.

The build was verified as x64. Physical LCD validation of the 900-frame clip is still open. More complex clips and larger overlays can still hit the budget.

## Release asset

Extract `TRCC-Mini-0.6.6.6-win-x64.zip`, exit Thermalright’s software, and run `TRCC-Mini.exe`. Compare the ZIP’s SHA-256 against `SHA256SUMS.txt`. The archive contains the application, the optional autostart scripts, license notices, and a corresponding source snapshot under `source/`. See the [README](README.md) for installation and build instructions.

This is an independent compatibility utility. The [naming review](TRADEMARKS.md) records the remaining trademark considerations.
