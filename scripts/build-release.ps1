# Builds the VEXORA release candidate: tests, self-contained publish, portable ZIP, offline and online installers, User Guide PDF, checksums.
# Usage:  powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 [-SkipTests] [-SkipInstaller]
param([switch]$SkipTests, [switch]$SkipInstaller)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

function Run($exe) { & $exe @args; if ($LASTEXITCODE -ne 0) { throw "$exe failed ($LASTEXITCODE)" } }

[xml]$props = Get-Content Directory.Build.props
$g = $props.Project.PropertyGroup
$version = $g.VersionPrefix
if ($g.VersionSuffix) { $version += "-$($g.VersionSuffix)" }
Write-Host "Building VEXORA $version"

$out = Join-Path $root 'artifacts'
$app = Join-Path $out 'app'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
# Remove old bin/obj so nothing stale is packaged.
Get-ChildItem $root -Directory -Filter 'Vexora.*' | ForEach-Object {
    foreach ($d in 'bin', 'obj') { $p = Join-Path $_.FullName $d; if (Test-Path $p) { Remove-Item $p -Recurse -Force } }
}

Run dotnet restore VEXORA.slnx
Run dotnet build VEXORA.slnx -c Release --no-restore
if (-not $SkipTests) { Run dotnet test VEXORA.slnx -c Release --no-build }
Run dotnet publish Vexora.App -c Release -r win-x64 --self-contained true '-p:DebugType=none' '-p:DebugSymbols=false' -o $app

# VideoLAN's package copies every architecture. Only win-x64 is used, and .lib files are for developers.
foreach ($extra in 'libvlc\win-x86', 'libvlc\win-arm64') {
    $p = Join-Path $app $extra
    if (Test-Path $p) { Remove-Item $p -Recurse -Force }
}
Get-ChildItem (Join-Path $app 'libvlc') -Recurse -File -Filter *.lib | Remove-Item -Force

foreach ($required in 'Vexora.exe', 'coreclr.dll', 'libvlc\win-x64\libvlc.dll', 'libvlc\win-x64\libvlccore.dll', 'libvlc\win-x64\plugins') {
    if (-not (Test-Path (Join-Path $app $required))) { throw "Publish is incomplete, missing: $required" }
}
$forbidden = Get-ChildItem $app -Recurse -File | Where-Object { $_.Name -match '\.(key|env|pfx|dpapi|log|pdb)$|^\.dev\.vars$|^subtitle-keys' }
if ($forbidden) { throw "Files that must not ship: $($forbidden.FullName -join ', ')" }

Copy-Item licenses $app -Recurse
Copy-Item LICENSE, docs\USER_GUIDE.md, THIRD-PARTY-NOTICES.md, "docs\RELEASE_NOTES.md" $app

$zip = Join-Path $out "VEXORA-$version-win-x64-portable.zip"
Compress-Archive -Path "$app\*" -DestinationPath $zip -CompressionLevel Optimal

$pdf = Join-Path $out 'VEXORA_User_Guide.pdf'
Copy-Item docs\VEXORA_User_Guide.pdf $pdf

if (-not $SkipInstaller) {
    $iscc = $env:ISCC
    if (-not $iscc) { $iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue).Source }
    if (-not $iscc) {
        $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Inno Setup 6 not found. Install it (winget install JRSoftware.InnoSetup) or pass -SkipInstaller.' }
    Run $iscc "/DAppVersion=$version" "/DSourceDir=$app" "/DOutputDir=$out" installer\vexora.iss

    # The online installer carries the hashes of exactly these two release assets.
    $pdfSha = (Get-FileHash $pdf -Algorithm SHA256).Hash.ToLower()
    $zipSha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
    $zipSize = (Get-Item $zip).Length
    $appSize = (Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum
    Run $iscc /DOnline "/DAppVersion=$version" "/DOutputDir=$out" "/DPayloadSha=$zipSha" "/DPayloadZipSize=$zipSize" "/DPayloadSize=$appSize" "/DPdfSha=$pdfSha" installer\vexora.iss
}

Get-ChildItem $out -File | Where-Object Extension -in '.zip', '.exe', '.pdf' | ForEach-Object {
    "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower())  $($_.Name)"
} | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Get-Content (Join-Path $out 'SHA256SUMS.txt')
