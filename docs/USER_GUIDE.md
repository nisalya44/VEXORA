# VEXORA user guide

## Install
Windows 10 or 11, 64-bit. The .NET runtime is included.

- **Installer:** run `VEXORA-<version>-win-x64-setup.exe`, choose "just me" or "all users", pick the folder, and optionally add a desktop shortcut.
- **Portable:** extract the whole ZIP to a folder and run `Vexora.exe`. Keep the `libvlc` folder beside it. Settings are still stored in your Windows profile, not in the folder.

The files are not code-signed, so Windows SmartScreen may warn you. Check the download against `SHA256SUMS.txt` first:
`Get-FileHash .\<file> -Algorithm SHA256`

**Online installer:** `VEXORA-<version>-win-x64-online-setup.exe` is a small download that fetches VEXORA, this guide
as a PDF and, optionally, FFmpeg during setup. It needs an internet connection.

## First-time setup
1. Open a file or folder from the top bar.
2. Add folders to the Library; folder monitoring keeps it up to date.
3. Open Preferences (Ctrl+,) for theme, audio output, subtitles and shortcuts.
4. Optional: `winget install Gyan.FFmpeg` enables convert, remux, trim, burn-in and editing tools.

## Supported media
- Library video: MP4, MKV, AVI, MOV, WMV, WebM, M4V, MPG, MPEG, FLV. With "additional formats": TS, M2TS, MTS, 3GP, OGV, VOB, DIVX, ASF.
- Library audio: MP3, FLAC, WAV, M4A, OGG, AAC, WMA, Opus. Additional: MKA, AIFF, APE, WV, MPC, AC3, DTS.
- Network: direct http, https and rtsp links, including HLS and DASH.

## Playback shortcuts (defaults, editable in Preferences)
| Key | Action |
|---|---|
| Space / X | Play or pause / stop |
| N / P | Next / previous |
| Left, Right | Seek (Shift: short, Ctrl+Shift: 1 minute) |
| Up, Down, M | Volume, mute |
| F / Ctrl+M | Full screen / mini player |
| Ctrl+T | Jump to time |
| Ctrl+B | Add bookmark |
| Shift+[ , Shift+] , Shift+L | A-B repeat: set A, set B, clear |
| S / V / B | Subtitles on-off / next subtitle / next audio track |
| Ctrl+O / Ctrl+Q | Open file / quit |

## Subtitles
Load local files or use the subtitle finder. Podnapisi and Addic7ed need no key; OpenSubtitles and SubDL need your own key (Preferences > Your own API keys).

## Library, playlists and queue
The Library supports search, favorites, tags and Smart Playlists. Playlists import and export M3U. **Exported M3U files contain full addresses, including any password or token.**

## IPTV and TV guide
Import an M3U playlist in the IPTV manager. For programme data open **Media > TV Guide**, add an XMLTV source (`.xml` or `.xml.gz`), then **Refresh now**. Link unmatched channels under **Mapping**.

## Movies and TV
**View > Movies and TV Shows** recognises titles from file names and tracks watched state. **Search online** fetches TMDb details and artwork only when you ask. Search text is sent to the VEXORA proxy, which forwards it to TMDb. Limits per IP address: 30 searches and 60 detail lookups a minute. Saved details work offline.

This product uses the TMDB API but is not endorsed or certified by TMDB.

## Preferences and backup
Data lives in `%LocalAppData%\VEXORA`. Preferences can export and import a preferences backup; it does not include the library, playlists or subtitle keys. For a full backup, close VEXORA and copy that folder. Protected network addresses and keys can only be decrypted by the same Windows account.

## Troubleshooting
- **Stutter on a weak PC:** Preferences > Low-end PC mode.
- **Conversion tools unavailable:** install FFmpeg and restart, or use "Locate FFmpeg".
- **Error message:** see `%LocalAppData%\VEXORA\vexora-error.log`. Review it before sharing; file paths remain.
- **Online details fail:** wait a minute (rate limit) and check your connection.

## Known limitations
See `RELEASE_NOTES.md`.

## Uninstall
Use Windows Settings > Apps > VEXORA (portable: delete the folder; turn off "Start with Windows" first). Your settings and media are kept. To erase settings too, delete `%LocalAppData%\VEXORA`.
