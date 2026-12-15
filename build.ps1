param([switch]$PrepareOnly)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$deps = Join-Path $PSScriptRoot 'deps'
$cache = Join-Path $deps 'cache'
New-Item -ItemType Directory -Force -Path $cache | Out-Null
function Get-VerifiedAsset([string]$Name,[string]$Url,[string]$Sha256) {
    $path = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $path)) {
        Invoke-WebRequest -Uri $Url -OutFile $path -TimeoutSec 300
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Sha256) {
        throw "Unexpected SHA256 for $Name. Check the upstream release and cached file."
    }
}
Get-VerifiedAsset 'TS3AudioBot_dotnetcore3.1.zip' 'https://github.com/Splamy/TS3AudioBot/releases/download/0.12.0/TS3AudioBot_dotnetcore3.1.zip' 'B551837B5FCC49036B2CE9A6F5847E49A815D2B05F15EE3D991BBBBE9F91B29C'
Get-VerifiedAsset 'ffmpeg-8.0.1-essentials_build.zip' 'https://github.com/GyanD/codexffmpeg/releases/download/8.0.1/ffmpeg-8.0.1-essentials_build.zip' 'E2AAEAA0FDBC397D4794828086424D4AAA2102CEF1FB6874F6FFD29C0B88B673'
Get-VerifiedAsset 'yt-dlp.exe' 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp.exe' '4ECF269CF8D492DF9A1E5C8B52658A2B531BB18CB7739045229707FA3D8C76B6'
Expand-Archive "$cache/TS3AudioBot_dotnetcore3.1.zip" "$cache/ts" -Force
Expand-Archive "$cache/ffmpeg-8.0.1-essentials_build.zip" "$cache/ff" -Force
foreach ($file in 'TSLib','BouncyCastle.Crypto','Chaos.NaCl','Heijden.Dns.Portable','Newtonsoft.Json','NLog','System.IO.Pipelines') {
    Copy-Item "$cache/ts/$file.dll" $deps -Force
}
Copy-Item "$cache/ts/lib/x64/libopus.dll","$cache/yt-dlp.exe","$cache/ff/ffmpeg-8.0.1-essentials_build/bin/ffmpeg.exe" $deps -Force
Copy-Item "$cache/ff/ffmpeg-8.0.1-essentials_build/LICENSE" "$deps/FFmpeg-LICENSE.txt" -Force
if ($PrepareOnly) { return }
dotnet build TS3DJ.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
dotnet bin/Release/net8.0/DJ7.dll --test
if ($LASTEXITCODE -ne 0) { throw 'Offline check failed' }
