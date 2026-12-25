# VEXORA 1.0.0-rc.8 (release candidate, not the stable release)

## New in rc.8
- Updated 146-page user guide with screenshots.
- No app feature changes since rc.7.

# VEXORA 1.0.0-rc.7 (release candidate, not the stable release)

## New in rc.7
- Button outlines show only when you point at them.
- The Library button opens and closes the side panel.

# VEXORA 1.0.0-rc.6 (release candidate, not the stable release)

## New in rc.6
- SubDL results also work without setup in official builds.
- OpenSubtitles search works without any setup in official builds. More subtitle websites.
- Find subtitles: buttons for more subtitle websites (including Sinhala sites) and for adding your OpenSubtitles or SubDL key.
- Clearer VEXORA-style buttons.
- Extra Loud now unlocks volume up to 800% (400% without it). It no longer changes the tone.
- The gain in dB is shown next to the volume, and the percentage is now linear (50% = -6.02 dB).
- The default volume for new installs is 100%.

# VEXORA 1.0.0-rc.5 (release candidate, not the stable release)

## New in rc.5
- New VEXORA logo and icons.
- Scroll the mouse wheel over the progress bar to seek.
- Ctrl+Z brings back removed tracks, cleared or deleted playlists and removed queue entries.

# VEXORA 1.0.0-rc.4 (release candidate, not the stable release)

## Fixed in rc.4
- The video or visualizer layer no longer stays on top of other apps after using the mini player.
- Preferences and other VEXORA windows are kept above the video area.
- The mini player shows the visualizer for music instead of a black box.
- Video and music opened from File Explorer ("Open with") now play.
- Opening another file plays it in the VEXORA window that is already open.
- Select several files and choose "Send to > VEXORA" to add them all to the playlist.
- Numpad 0 goes back to the start of the video or song.

# VEXORA 1.0.0-rc.3 (release candidate, not the stable release)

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
- Renaming a file loses its watched mark and manual corrections.
- See README.md for the limits of individual tools.
