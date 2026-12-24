# VEXORA 1.0.0-rc.2 (release candidate, not the stable release)

First packaged build for Windows 10/11 x64: VLC-style player, library, playlists, subtitles, IPTV and guide,
recording, conversion tools, and movie/TV details.

## Changes since Phase 7Q
- The error log is written to `%LocalAppData%\VEXORA`, so it works from a read-only install folder.
- A failure during startup now closes VEXORA instead of leaving a hidden process.
- Version information, portable ZIP, installer, checksums and CI.

## Known limitations
- Not code-signed.
- x64 only. `rtsps` is not supported.
- FFmpeg is not included.
- The new TMDb rate limiter must be deployed and verified separately.
- Renaming a file loses its watched mark and manual corrections.
- See README.md for the limits of individual tools.
