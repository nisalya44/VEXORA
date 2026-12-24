# VEXORA 1.0 release checklist

## Audit (targeted review, not a line-by-line audit)
Reviewed: startup and shutdown, settings and library persistence, write paths, version display, proxy tests, a quick secret search.
Not reviewed in depth: playback, recording, conversion internals, memory behaviour, performance.

Fixed: error log in the install folder; windowless process after a startup failure.

## Test report
| Check | Result |
|---|---|
| Proxy unit tests | 13/13 pass |
| Durable Object tests | 9/9 pass |
| Vexora.Core Release build | pass, 0 warnings |
| Release build and .NET tests (owner PC, Windows) | 673/673 pass, 25 analyzer warnings in tests |
| Publish, ZIP, installer (owner PC) | built; rebuild after trimming LibVLC to x64 |
| Manual tests | NOT RUN |

`npm audit` reports 2 moderate advisories in dev-only test tooling (vitest < 4.1.11). Nothing from it ships.

## Blockers before publishing 1.0
- [ ] CI is green on Windows (build, tests, packaging)
- [ ] License decision: LibVLC's Windows package contains GPL plugins. Remove them, or release under GPL-compatible terms
- [ ] Add a LICENSE file and third-party license texts
- [ ] Deploy and verify the proxy (tmdb-proxy/SECURITY.md)
- [ ] Manual tests below
- [ ] Owner approval

## Manual tests (Windows 10 and 11)
- [ ] Install, start, shortcuts and icon; uninstall keeps `%LocalAppData%\VEXORA`
- [ ] Portable ZIP runs on a PC without .NET
- [ ] Video and audio playback, playlists, queue, close while playing (no process left)
- [ ] Subtitle load and download
- [ ] Movie and TV recognition, TMDb details and artwork
- [ ] Convert and remux
- [ ] Folder monitoring, themes, preferences backup and restore, Low-end PC mode
- [ ] Network stream, IPTV, mini player

## Online installer (publish the draft release first; NOT RUN yet)
- [ ] Owner accepts the download of the GPL v3 FFmpeg build from gyan.dev
- [ ] Clean Windows 10 and 11 install, with and without FFmpeg; playback works without it
- [ ] Compatible FFmpeg on PATH: the option is hidden. Media tools work with the downloaded one
- [ ] Disconnect during download, retry, cancel; low disk space
- [ ] Wrong hash is rejected and nothing is installed
- [ ] Custom folder, all users, upgrade, uninstall (keeps `%LocalAppData%\VEXORA`)
- [ ] "VEXORA User Guide" shortcut opens the PDF
- [ ] Offline installer and portable ZIP still work

## Stable build
Remove `VersionSuffix` in `Directory.Build.props`, rebuild and retest.
