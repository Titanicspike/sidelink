# Downloads the pinned mihomo release into windows/vendor and checks it against a known hash.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$version = 'v1.19.34'
$zipHash = 'CD6738D4648CC1A5F48049A1343B697AB510889D648F045C5C780FC1AB443A79'
# Keep in step with Mihomo.ExpectedSha256, which the app checks before every launch.
$exeHash = '5A0231811A80B27477EBDEE15684B41946D01AFBD2114534E9A4B256125CA147'

$vendor = Join-Path $PSScriptRoot 'vendor'
$exe = Join-Path $vendor 'mihomo.exe'
if ((Test-Path $exe) -and (Get-FileHash $exe).Hash -eq $exeHash) { "mihomo $version is already here"; return }

New-Item -ItemType Directory -Force $vendor | Out-Null
$name = "mihomo-windows-amd64-compatible-$version.zip"
$zip = Join-Path $vendor $name
Invoke-WebRequest "https://github.com/MetaCubeX/mihomo/releases/download/$version/$name" -OutFile $zip
if ((Get-FileHash $zip).Hash -ne $zipHash) { Remove-Item $zip; throw 'The mihomo download does not match its known hash' }
Expand-Archive $zip $vendor -Force
Remove-Item $zip
Move-Item (Join-Path $vendor 'mihomo-windows-amd64-compatible.exe') $exe -Force
if ((Get-FileHash $exe).Hash -ne $exeHash) { Remove-Item $exe; throw 'mihomo.exe does not match its known hash' }
"mihomo $version is ready"
