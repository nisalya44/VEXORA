# VEXORA (Phase 1)
Needs Windows 10/11 x64 and the .NET 10 SDK.

    dotnet build VEXORA.slnx -c Release
    dotnet run --project Vexora.App -c Release
    dotnet publish Vexora.App -c Release -r win-x64 --self-contained -o publish

Run publish\Vexora.exe. Keep the whole publish folder, including libvlc\.
