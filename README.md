# VEXORA

[User guide](docs/USER_GUIDE.md) · [Release notes](docs/RELEASE_NOTES.md) · Build a release: `scripts\build-release.ps1`
Needs Windows 10/11 x64 and the .NET 10 SDK.

    dotnet build VEXORA.slnx -c Release
    dotnet run --project Vexora.App -c Release
    dotnet publish Vexora.App -c Release -r win-x64 --self-contained -o publish

Run publish\Vexora.exe. Keep the whole publish folder, including libvlc\.

**Weak PC?** Preferences > *Low-end PC mode* (Automatic by default).

## Audio and subtitle shortcuts (Phase 2D)
| Key | Action |
|---|---|
| S | Subtitles on / off |
| V | Next subtitle track (cycles through, then off) |
| B | Next audio track |
| J / K | Audio delay -50 / +50 ms |
| G / H | Subtitle delay -50 / +50 ms |
| Ctrl+0 | Reset both delays |

Preferences (output device, equalizer, subtitle style) are stored in `%LocalAppData%\VEXORA\settings.json`.

## Video effects (Phase 3A)
Open **Video > Video Effects...** (Ctrl+E). Everything is applied live by LibVLC while the video plays; the video file is never changed.

- **Picture:** brightness, contrast, saturation, hue and gamma, with presets (Original, Cinema, Vivid, Bright, Warm, Cool). Moving a slider switches the preset to Custom. Warm and Cool are approximations (hue shift + saturation), and this is not colour grading or HDR processing.
- **Zoom:** fit to window, 1.0x (original size), 1.25x, 1.5x, 2.0x or a custom factor. Not every video output supports scaling.
- **Aspect ratio:** original/automatic, 16:9, 4:3, 21:9, 1:1, 16:10 or a custom W:H ratio. Forcing a ratio that differs from the video's own stretches it.
- **Crop:** none, 16:9, 4:3, 1:1 or custom pixel borders (left, top, right, bottom). Crop cuts the edges; aspect ratio reshapes the whole picture.
- **Deinterlacing:** off or one of LibVLC's built-in filters. Only useful for interlaced video.

Video settings are stored in the same `settings.json`, under `Video`. Two switches decide whether the picture, or zoom/aspect/crop, carry over to the next video.


## Smart timeline, chapters and bookmarks (Phase 3B)

- **Timeline** (control bar): click or drag to seek. While dragging only a preview time is shown; one seek is sent when you let go. Hover shows the time (and chapter). Hours keep counting past 24, e.g. `25:15:30`.
- **Bookmarks** (side panel, *Bookmarks* tab, or `Ctrl+B`): per-file, with name and note, shown as gold diamonds above the timeline. Click a diamond or double-click a row to jump. `Ctrl+Left` / `Ctrl+Right` go to the previous / next bookmark, `Ctrl+Shift+B` shows the tab.
- **Chapters**: shown as notches on the timeline and in *Playback > Chapters* when the file contains them. `Ctrl+PageUp` / `Ctrl+PageDown` change chapter. Files without chapters simply show none.
- **Jump to Time** (`Ctrl+T`, *Playback* menu): type `HH:MM:SS`, `MM:SS` or seconds.
- Bookmarks are saved in `%LocalAppData%\VEXORA\settings.json` under the session data. *Reset preferences* and preferences backup/import never touch them.
- No video thumbnail preview: it would need a second decoder running next to playback, which is not worth the risk to stability.

## Network streams (Phase 4B)
**Media > Open Network Stream...** plays direct media links over `http`, `https` and `rtsp`, including HLS and DASH.
Not supported: `rtsps` (the bundled LibVLC 3.0.24 has no module for it), `udp`/`rtp` (not verified), and web pages such as video sites.
Streams work in playlists, the queue and M3U/M3U8 files. They get no resume position, bookmarks or Recent History entry.
A connection is abandoned after 30 seconds and is never retried automatically.
A URL saved in a playlist is stored as typed, including any password or token in it.

## TV guide / EPG (Phase 4D)
**Media > TV Guide...** Add an XMLTV guide (`.xml` or `.xml.gz`, file or http/https URL) under *Sources…*, then *Refresh now*.
- Channels match by TVG ID, else by a unique name. Link the rest under *Mapping…*.
- Scheduled refresh is off by default and only runs while VEXORA is open.
- Guides are cached in `%LocalAppData%\VEXORA\epg\` (yesterday to 8 days ahead). A failed refresh keeps the last good guide.
- Feed URLs (including tokens) are stored as typed in `sources.json`.
- No recording, catch-up, reminders or remote logos.

## Convert / Save (Phase 5A)
**Media > Convert / Save...** converts one local file to MP4, MKV, MP3, M4A, WAV or FLAC. It needs FFmpeg, which is not bundled:
`winget install Gyan.FFmpeg` (then restart VEXORA), or use *Locate FFmpeg...*. Only formats your build can encode are listed.
The first video and first audio track are kept; subtitles are not. Encoding is software (CPU) only. The source is never changed.
If VEXORA is killed mid-conversion, a hidden-style `.vexora-*.vxpart` file can remain in the output folder; it is safe to delete.

## Remux / Export (Phase 5E)
**Media > Remux / Export...** copies selected streams of one local file into another container.

- **Remuxing vs transcoding:** remuxing only repackages the existing streams (`-c copy`), so it is fast and lossless. Transcoding (Convert / Save) re-encodes. VEXORA never re-encodes here; an incompatible selection is refused.
- **FFmpeg** (with FFprobe) must be installed, as for Convert / Save. Only containers your build can write are listed.
- **Selecting streams:** tick the streams to keep. *Recommended* ticks everything the chosen container accepts.

| Container | Accepted (conservative list, not every possible codec) |
|---|---|
| MKV | Common video and audio codecs, SRT, ASS/SSA, WebVTT, PGS, DVD and DVB subtitles, attachments. No cover art. |
| MP4 | H.264, HEVC, AV1, VP9, MPEG-2/4; AAC, MP3, AC-3, E-AC-3, ALAC; mov_text; JPEG/PNG cover art |
| MOV | H.264, HEVC, MPEG-4, ProRes, MJPEG; AAC, MP3, AC-3, ALAC, PCM; mov_text |
| WebM | VP8, VP9, AV1; Opus, Vorbis; WebVTT |
| MPEG-TS | H.264, HEVC, MPEG-1/2; AAC, MP3, MP2, AC-3, E-AC-3; DVB subtitles |

- **Subtitle export:** SubRip to `.srt`, ASS/SSA to `.ass`, WebVTT to `.vtt`, one file per stream. There is no text conversion or OCR, so bitmap subtitles can only stay in MKV (or TS for DVB).
- **Queue:** remux jobs use the same persistent queue. The stream selection and container are saved with the job. The output is probed before it replaces or becomes the destination; anything that could not be preserved is reported in the job message.

## Batch remux (Phase 5F)
**Media > Remux / Export...** accepts several files at once.

- *Add files* and *Remove file* work until you press *Add to queue*. Each file is analysed separately and shows its own status.
- The output container, destination folder and metadata/chapter options are shared.
- Each file starts with the recommended streams for the chosen container. Highlight a file to change its ticks; they apply to that file only and are kept if you change the container. *Reset file* and *Reset all* return to the recommendation.
- Every file becomes its own queue job (one per subtitle stream for SRT/ASS/VTT). A file that cannot be queued is listed with the reason and the others are still added; a job that fails later does not stop the queue.
- Names that already exist, or are already claimed by a queued job, get a number such as `film_remux (2).mkv`. Sources are never overwritten.

## Frame-accurate clip extraction (Phase 5H)
In **Media > Trim / Extract Clip...** choose *Frame-accurate* to re-encode the clip so it starts and ends where you asked. *Lossless stream copy* (below) stays the default, and VEXORA never switches between them by itself.

- Uses the Phase 5C encoding profiles (codec, quality, speed, hardware, audio bitrate) and the same persistent queue. Audio codec: AAC, Opus, FLAC or MP3, where the container allows it.
- Times count from the start of the file. The frame at the start time is included; the frame at the end time is not. Frame step buttons move through the file's own frame timestamps, so they also work with variable frame rates.
- The output is checked (streams, codecs, duration, sync, frame count) before it is saved.
- Limits: output is 8-bit (HDR is not preserved); subtitles already on screen at the start may be missing; picture subtitles only copy where the container supports them; one video stream per clip; accuracy cannot be guaranteed for sources with missing or broken timestamps.

## Lossless trim / clip extraction (Phase 5G)
**Media > Trim / Extract Clip...** copies part of one local file with `-c copy`. Nothing is re-encoded.

- Enter start and end as `HH:MM:SS.fff`, `MM:SS` or seconds, pick streams and a container, then *Add to queue*. The window stays open so you can queue more clips.
- **Not frame-accurate.** Video can only start on a keyframe, so the clip begins at the last keyframe at or before your start, sometimes several seconds early. The window shows that point. The end can be off by a few frames, and sound by one audio packet.
- Subtitles already on screen when the clip begins may be missing.
- Cover art and standalone subtitle files are not available for clips. MPEG-TS sources seek less precisely; a clip whose picture would start late is rejected.
- The output is probed (streams, codecs, duration) before it is saved. Existing names get a number; the source is never changed.

## Chapter editor (Phase 6E)
**Media > Edit Chapters...** adds, renames, retimes, reorders and removes the chapters of one local file. It needs FFmpeg.
It saves a new `name_chapters` copy by stream copy and checks streams, tags, cover art and every chapter with FFprobe. The original is never modified.

- Supported: MP4, M4V, M4A, M4B, MOV, MKV, MKA, WebM, MP3.
- Not supported: OGG, OGA, Opus, FLAC, WAV (FFmpeg cannot write their chapters reliably).
- Chapters are in time order and cannot overlap. **Move earlier / later** swaps two neighbours, keeping each title and length.
- MP4, M4V, M4A, M4B and MOV cannot store gaps: the first chapter starts at 0, each starts where the previous ends and the last ends with the media (**Close gaps**). Times are kept to 1 ms. MKV, MKA and WebM keep nanoseconds.
- Only chapter titles and times are written. Matroska editions, nested chapters and per-chapter languages are not kept.
- **Import / Export** use FFmetadata text files.
- **Jump to start** seeks only when the edited file is already loaded in the player.

## Batch chapter manager (Phase 6F)
**Media > Batch Edit Chapters...** changes the chapters of several local audio and video files at once. It needs FFmpeg.
Each changed file becomes its own queue job that saves a new `name_chapters` copy by stream copy and verifies it with FFprobe. Originals are never modified.

- **All files:** keep the original chapters, replace them with one imported FFmetadata template, or remove all.
- **Selected file:** follow the batch, keep, use the shared template, remove all, edit individually, or import its own FFmetadata file. Changing a list affects that file only.
- A template is checked against each file's own length and format. It is never shortened, stretched or shifted to fit.
- MP4, M4V, M4A, M4B and MOV need the last chapter to end with the media, so one template fits only files whose durations match it (within 100 ms).
- Files that are unchanged are skipped. A file that cannot be saved shows why and does not stop the others.
- The supported formats and limits are those of the chapter editor above.
- Unapplied edits and the file list are not saved when the window closes; queued jobs are.

## Metadata editor (Phase 6A)
**Media > Edit Metadata...** edits title, artist, album, album artist, genre, year/date, track number and comment of one local file. It needs FFmpeg.
It always saves a new `name_tagged` copy by stream copy and checks it with FFprobe. Streams, chapters, attachments and cover art are kept, or the save fails.

- Supported: MP4, M4V, M4A, M4B, MOV, MKV, MKA, WebM, MP3, FLAC, OGG, OGA, Opus, WAV.
- MOV cannot store album artist or track number. WAV cannot store album artist.
- Refused: Ogg/Opus with cover art, files with data tracks (common in camera and phone MOV/MP4), AVI, TS and other types.
- Other tags that the container drops are listed in the result message.

## Batch metadata editor (Phase 6B)
**Media > Batch Edit Metadata...** edits several local files at once, with the same formats and limits as the single-file editor.

- *All files* tab: per field, **Keep**, **Set** or **Clear**.
- *Selected file* tab: per field, **Use batch**, **Keep original**, **Set** or **Clear**. Set with an empty box changes nothing.
- Fields a format cannot store are skipped for that file and listed in its status.
- Each file gets its own `name_tagged` copy and queue job. A file that fails or cannot be edited does not stop the others.

## Embedded artwork (Phase 6C)
**Media > Embedded Artwork...** previews, extracts, adds, replaces and removes cover art of one local file. It needs FFmpeg.
Changes are saved as a new `name_cover` copy by stream copy; the result, including picture bytes, is verified.

- Add, replace, remove, extract: MP3, FLAC, M4A, M4B, MP4, M4V, MKV, MKA.
- Ogg and Opus: extract and remove only. MOV, WebM, WAV and other types are not supported.
- New artwork must be JPEG or PNG, up to 20 MB. With several pictures, only the selected one is replaced or removed.
- Files with data tracks are refused.

## Batch embedded artwork (Phase 6D)
**Media > Batch Embedded Artwork...** changes the cover art of several local files at once. It needs FFmpeg.

- *All files* tab: **Keep original** (default), **Add**, **Replace** or **Remove**, plus one shared JPEG/PNG image for Add and Replace.
- *Selected file* tab: override the operation, give the file its own image, and pick which picture to change.
- **Add** only applies to files without artwork. **Replace** and **Remove** need existing artwork.
- A file with several pictures is not changed until you pick one; the others are preserved.
- Formats and restrictions are the same as for single files (above).
- Each changed file gets its own `name_cover` copy and queue job; taken names get a number. Sources are never overwritten.
- Streams are copied, not re-encoded. Metadata, chapters, other streams and picture bytes are verified.
- A file that cannot be changed shows why and does not stop the others. Do not change or move a chosen image until its jobs finish.
- **Remove from list** does not delete files or cancel queued jobs.

## Embedded subtitle tracks (Phase 6G)

**Media > Embedded Subtitle Tracks...** lists the subtitle streams inside a local file. You can add one external file, edit title, language, default and forced, remove single tracks or all of them, and combine these in one queued job. Requires your own FFmpeg.

This changes the file's contents. **Add Subtitle File...** only loads a subtitle for playback, and **Remux / Export** extracts subtitles to files.

| Container | Subtitle codecs kept | External files you can add | Title | Forced |
|---|---|---|---|---|
| MKV | SRT, ASS/SSA, WebVTT, PGS, DVD, DVB | .srt .ass .ssa .vtt | yes | yes |
| WebM | WebVTT | .vtt | yes | yes |
| MP4, M4V | mov_text | none | no | yes |
| MOV | mov_text | none | no | no |

Everything is stream copy: video, audio and subtitles are never re-encoded or converted, so incompatible combinations are refused (convert the subtitle yourself first, or use an MKV source). Other containers, including TS and AVI, are not supported.

Limitations:

- One external file per job; UTF-8 (or UTF-16 with BOM), at most 20 MB. No batch editing.
- Language is a three-letter ISO 639-2 code or empty.
- Other flags (such as hearing-impaired) are preserved, not editable. A job fails if the output loses one.
- MP4, M4V and MOV need one default subtitle track whenever any subtitle remains.
- ASS fonts are not embedded automatically.

The result is a new `name_subtitles.ext` copy (numbered when taken). The original is never written. The output is checked with FFprobe (streams, codecs, languages, titles, flags, tags, chapters, subtitle entry counts, cover art, duration) and discarded if anything differs.

## Batch embedded subtitle tracks (Phase 6H)

**Media > Batch Embedded Subtitle Tracks...** changes the subtitle tracks of many local files. It uses the same rules, containers, codecs, limitations and verification as the single-file tool above.

- All files: **Keep original**, **Add shared subtitle** (one .srt/.ass/.ssa/.vtt with title, language, default and forced) or **Remove all subtitles**.
- Per file: follow the batch, keep, use the shared file, remove all, add its own file, or edit tracks individually. Changing a track switches that file to its own edit.
- A shared or own file marked Default takes the Default flag from that file's existing subtitle tracks.
- External files need MKV (all four types) or WebM (.vtt only). MP4, M4V and MOV cannot take one; their mov_text tracks can be edited or removed.
- Each changed file is an independent queue job writing `name_subtitles.ext` (numbered when taken). Unchanged files are skipped and an unsuitable file is reported without stopping the others. Originals are never written.
- The external file's size and SHA-256 are checked when queueing and again when the job runs.

This changes copies of media files. **Embedded Subtitle Tracks...** does one file, **Add Subtitle File...** only affects playback, and **Remux / Export** extracts subtitles.

## Security and network behaviour (Phase 7B)

**API keys**
- VEXORA ships with no subtitle provider keys. Add your own under **Preferences > Your own API keys > API keys...**. Without them, OpenSubtitles and SubDL are left out; Podnapisi and Addic7ed need no key.
- Saved keys are encrypted with Windows DPAPI for your Windows account in `%LocalAppData%\VEXORA\subtitle-keys.dat`. They are not in `settings.json` or preference backups.
- Builds made before Phase 7B could embed keys in the executable. Treat any key used that way as exposed and regenerate it.

**Subtitle requests**
- HTTPS only, on the default port, to the provider's own domain. Every redirect is checked. Keys are sent only to the provider's API host.
- Responses are capped at 10 MB, searches and downloads time out after 25 seconds, and requests are limited to one per second per provider.
- Archive paths are never used for writing. Content is checked before saving, existing files are never overwritten, and partial files are removed.

**Limitations**
- DPAPI does not protect keys from other programs running under your Windows account.
- TV guide, IPTV and network stream addresses may use plain HTTP, because many sources offer nothing else. The guide importer refuses HTTPS to HTTP redirects. Stream redirects are handled by LibVLC and are not checked by VEXORA.
- Saved stream, IPTV and guide addresses are encrypted at rest (see Protected network addresses below).
- The crash log (`vexora-error.log`) removes address paths, queries and common key formats, but cannot recognise every possible secret. File paths remain.
- The subtitle check confirms the format, not that the text is correct or matches the video.

## Protected network addresses (Phase 7C)

VEXORA encrypts network addresses with Windows DPAPI (current user) before saving them, whether the secret is in the user name, path or query.

**Encrypted:** stream addresses and their title keys in `playlists.json`; IPTV stream and logo addresses in `iptv-catalog.json`; guide feed addresses in `epg/sources.json`; channel links and icons in the guide cache; any address in `recent.json`; the `.bak` copies of these files.

**Not encrypted:** local file paths, names, titles, groups, tags, programme listings, `settings.json` (it keeps local paths only), subtitle keys (encrypted separately), and M3U files you import or export.

**Upgrading:** older plain addresses are encrypted the first time each store is opened (IPTV and guide data when first used). A damaged or leftover copy that contains addresses is encrypted whole as `*.dpapi`, not deleted. A catalogue saved by a newer VEXORA is left as it is. Older VEXORA versions cannot use protected addresses, so back up `%LocalAppData%\VEXORA` first if you may downgrade, and delete that backup afterwards.

**Another Windows account or PC:** DPAPI data cannot be decrypted there. Affected entries show as locked and are kept unchanged. To restore them, use the original account. Otherwise add the stream again, refresh or re-import the IPTV playlist from its M3U file, or edit the guide source and enter its address. Export to M3U on the old account before moving. On re-import, favourites and custom names carry over to channels matched by TVG ID or channel number; other changed channels stay listed as locked, marked missing.

**Export:** M3U files contain complete addresses, including passwords and tokens. VEXORA asks before writing them.

**Limitations**
- Encryption at rest does not make HTTP or RTSP connections secure. They can still be read on the network.
- Programs running under your Windows account can decrypt the data. Addresses are also in memory while VEXORA runs, and are passed to LibVLC.
- Overwritten plain text may still be recoverable from the disk, and copies in Windows backups or cloud sync are not changed.

## Mouse wheel and VLC-style shortcuts
**Preferences > Playback** sets each wheel axis over the video and control bar: Ignore, Volume, Position or Position reversed. Default: up/down = volume, left/right = position.

| Key | Action |
|---|---|
| ] / [ / = | Faster / slower / normal speed |
| Ctrl+Shift+Right / Left | Jump 1 minute |
| E | Next frame |
| T | Show position |
| R / L | Shuffle / repeat mode |
| Shift+A | Next audio device |
| Shift+V | Previous subtitle track |
| A / Shift+C / Z | Cycle aspect ratio / crop / zoom |
| D | Deinterlace on / off |
| Ctrl+Q | Quit |

## VLC-style settings
Preferences has a new **Audio, Video & Codecs** page: interface behaviour, audio, video, subtitle, codec and network options. Time-stretching, volume normalization and replay gain apply after a restart; the other file options apply to the next file opened.

## Burn subtitles (Phase 7E)

**Media > Burn Subtitles...** draws one subtitle track into the picture, so it shows in every player. **Embedded Subtitle Tracks** is different: it adds selectable tracks without re-encoding.

- **Embedded:** choose the video, then the track. Nothing is selected for you.
- **External:** choose a file, or pick one from the video's folder (where Smart Subtitle Finder saves by default). `.srt`, `.ass`, `.ssa`, `.vtt`, MicroDVD `.sub`, VobSub `.idx` + `.sub`, `.sup`. Text files must be UTF-8 or UTF-16.
- **Tested:** SRT, ASS, SSA, WebVTT, MicroDVD, VobSub, PGS, DVD and DVB pictures. MOV_TEXT and other decoders are accepted but not covered by a test.
- **FFmpeg:** text needs the `subtitles` filter (a build with libass); pictures need `overlay`. If something is missing, the window says what.
- **Quality:** the video is always re-encoded. Audio is copied when the container allows it. HDR is not tone-mapped.
- **Output:** MP4 or MKV. Existing files are never overwritten. The burned track is removed unless you keep it. MP4 keeps only text tracks, and may show the first one by default.
- Picture subtitles larger than the video's shape are scaled to fit inside the frame.

**Troubleshooting:** "no 'subtitles' filter" means install a full FFmpeg build. "No subtitle line would be visible" means check that the file matches the video, and check the delay.

## A-B repeat

Playback > A-B Repeat, or the A-B button (A, then B, then off). Shortcuts: Shift+[ sets A, Shift+] sets B, Shift+L clears.
Works with local files and seekable streams. Loop points are never saved. Seeking outside the range, Stop or changing media clears the loop.

## Floating mini player

Video > Floating Mini Player, the button beside Fullscreen, or Ctrl+M. It moves the same video surface into a small window, so playback is not restarted.
Drag the title or video to move it, resize from the edges, click to pause, double-click for full screen (returns to VEXORA), Esc to return.
The pin button toggles Always on Top; right-click the title to choose how soon the controls hide. Closing the mini player returns to VEXORA without stopping.

Limitations: dialogs open over the main window; crop or forced aspect settings can leave black bars in the mini player.

## Automatic library folder monitoring (Phase 7J)

VEXORA watches the folders you added to the library and updates it when media is added, changed, renamed, moved or deleted.

- On by default. Turn it off in **Preferences > Library > Monitor library folders automatically**. Turning it on again rescans once to catch up.
- It works only while VEXORA is open, and only watches your configured library folders.
- With **Include subfolders** on, new subfolders are included automatically. With it off, changes inside subfolders are ignored.
- Changes are grouped: the update starts about 2 seconds after the last change, and at least every 20 seconds during a long copy. Only one scan runs at a time.
- **Refresh** still works, and **Rescan library folders at startup** is a separate setting. With that off, changes made while VEXORA was closed appear after the first change or a Refresh.
- An unavailable folder is reported, its files are kept as Missing, and VEXORA checks every 30 seconds whether it is back.
- A renamed or moved file is a new library entry: favorites, tags and titles stay with the old path, as with Refresh.
- Network shares and some drives may not report every change. Use Refresh there. A watched removable drive may need VEXORA closed (or monitoring off) before Windows can eject it.

## Smart Playlists (Phase 7K)

A Smart Playlist stores rules, not files. Its members are worked out from your library.

- In the Playlist tab, choose **New Smart**, name it, add rules, pick **Match ALL** or **Match ANY** and a sort order.
- Pick one in the Smart Playlists box to see its files. The **...** menu has Play All, Add to Queue, Edit Rules, Rename, Duplicate and Delete.
- Rules: media type, file format, favorite, tag, title or file name, folder or path, date added, last played, length, artist, album, file state (present or missing).
- Membership updates after scans, folder monitoring, favorite, tag and title changes, removing files, play history changes and newly read file details.
- While one is showing, the files already listed keep their order and new matches are added at the end. The playing file stays until the list is next refreshed after you move on. Play All, or choosing it again after leaving, sorts it afresh.
- Manual playlists are never changed by it. Choose a playlist or **Back to ...** to return. Adding or opening a file that is not in the list returns to your playlist first.
- Definitions are saved in `%LocalAppData%\VEXORA\smart-playlists.json` when you save them.

Limitations:
- Length, artist and album are only known for files whose details VEXORA has already read (select a file in Library). Smart Playlists never scan for them.
- "Last played" uses Recent History (up to 100 entries). Clearing it, or turning off saving recent items, changes what "not in history" matches.
- The Smart Playlist on screen is not restored after a restart; your last manual playlist is.

## HDR output (Phase 7M)

Video Effects > HDR output: Automatic (default) or Force SDR (`--d3d11-hdr-mode=never`). Playback only, Direct3D11 output only, applied after restarting VEXORA. No in-app HDR detection, because LibVLC 3 does not report it. Picture quality has not been verified on HDR hardware. Convert, Trim and Burn Subtitles are unaffected.

## Audio mixer (Phase 7N)
Open it with **Audio > Audio Mixer...**.

- **Channel mode (live):** Original, Stereo, Reverse Stereo, Left, Right, Dolby Surround. The choice is saved and reapplied to each new media. LibVLC 3 has no "back to automatic" call, so choosing Original re-opens the current media (live streams pick it up on the next media). Dolby Surround only flags the stream as surround-encoded and may sound the same.
- **Speaker routing (restart required):** sends source channels to other speakers using LibVLC's `remap` filter. Shown as unavailable if the plugin is not in the build. It is combined with volume normalization, and also reaches the visualizer's analysis audio.
- **Limits:** no per-speaker volume, centre or LFE boost, and no 5.1/7.1 upmixing. Audible output depends on the source layout and the Windows audio device. Multi-channel output has not been verified on hardware.

## Movie & TV recognition (Phase 7L, core only)

Offline filename parsing, series/season grouping, next unwatched episode, and separate storage for corrections and watched state. View > Movies and TV Shows lists Library videos, plays them, marks watched and edits details. Videos are marked watched after playing to the end (or by hand); local posters (poster/folder/cover or matching .jpg/.png), progress, seasons and favorites are shown. There is a Recently watched view, and Smart Playlists have Movie/TV type, Watched and TV series rules. Embedded artwork is not used as a poster. Online details from TMDb are described under Phase 7O below.

## Online movie and TV details (Phase 7O, core)
In Movies and TV Shows, select a title and choose **Search online**. No key is needed: requests go through the proxy in `tmdb-proxy/`, which holds the token. Maintainers: see [tmdb-proxy/SECURITY.md](tmdb-proxy/SECURITY.md) for testing, deployment and the verification checklist, and set `TmdbClient.Proxy`. The proxy allows each IP address 30 searches and 60 detail lookups per minute. Nothing is requested until you search. Matches and posters are cached locally and work offline.

## Advanced movies and TV (Phase 7Q)
- **Details:** original title, overview, release or air dates, genres, runtime or season and episode counts, language, rating and votes.
- **Artwork:** backdrop and poster in the side panel. **Choose poster** / **Choose backdrop** offer up to 12 images (6 in Low-end PC mode, which also hides backdrops and episode stills).
- **Seasons and episodes:** select an episode or season and press **Load season info** for the overview, season poster, and each local episode's name, air date, runtime, rating and still. Episodes without a TMDb record are shown as such.
- **Refresh metadata** re-reads the matched record and keeps your images. **Refresh artwork** downloads the images again and keeps the ones you chose.
- **Renamed movies** keep their match when title and year are still recognisable and point to one TMDb record. Otherwise search again.
- **Offline:** details and images are stored under the VEXORA data folder (`tmdb-matches.json`, `tmdb-cache/`, `tmdb-art/`). Nothing is requested until you press a button, and a failed refresh keeps what you have. Local posters remain the fallback.

Limits: watched marks and manual corrections still follow the file path, so renaming a file loses them. Absolute episode numbering is not mapped to seasons. Season posters cannot be chosen manually. Images are limited to English and language-neutral ones. The proxy caches details for 24 hours, so a refresh may not show newer TMDb changes until then. Replies over 2 MB (very long seasons) are rejected.

## TMDb attribution
Online movie and TV details and posters come from the TMDB API. The notice and logo are shown under **Help > About VEXORA**.

This product uses the TMDB API but is not endorsed or certified by TMDB.

Website: https://www.themoviedb.org

## License

VEXORA is licensed under [GPL-3.0-or-later](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
