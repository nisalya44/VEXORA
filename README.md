# VEXORA
Needs Windows 10/11 x64 and the .NET 10 SDK.

    dotnet build VEXORA.slnx -c Release
    dotnet run --project Vexora.App -c Release
    dotnet publish Vexora.App -c Release -r win-x64 --self-contained -o publish

Run publish\Vexora.exe. Keep the whole publish folder, including libvlc\.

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

