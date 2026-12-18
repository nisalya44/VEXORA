# VEXORA (Phase 1)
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
