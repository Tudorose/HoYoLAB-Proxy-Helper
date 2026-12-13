#Requires -Version 5.1
<#
.SYNOPSIS
  One-click release: build plugin+helper, update manifest version, commit, tag, create GitHub Release, upload .hutao.
.PARAMETER Version
  Release version, e.g. 1.0.1
#>
param([Parameter(Mandatory=$true)][string]$Version)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be like 1.0.1" }

Write-Host "==> Updating manifest version to $Version"
$manifest = "HutaoProxyPlugin/manifest.json"
$json = Get-Content $manifest -Raw | ConvertFrom-Json
$json.version.major = [int]($Version.Split('.')[0])
$json.version.minor = [int]($Version.Split('.')[1])
$json.version.patch = [int]($Version.Split('.')[2])
($json | ConvertTo-Json -Depth 5) | Set-Content $manifest -Encoding UTF8

# Release builds must not embed PDB paths (they leak local directory names).
$buildArgs = @('-c', 'Release', '-p:DebugType=None', '-v', 'q')

Write-Host "==> Building ProxyHelper"
dotnet build ProxyHelper/ProxyHelper.csproj @buildArgs | Out-Null
if ($LASTEXITCODE -ne 0) { throw "ProxyHelper build failed" }

# The plugin package embeds everything under HutaoProxyPlugin/lib/, so the whole helper output has
# to be staged there - not only ProxyHelper.*, or its dependencies (BouncyCastle.Cryptography.dll)
# would be missing at run time.
$libDir = "HutaoProxyPlugin/lib/ProxyHelper"
Remove-Item "$libDir/*" -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $libDir -Force | Out-Null
Get-ChildItem "ProxyHelper/bin/Release" -File | Where-Object { $_.Extension -ne '.pdb' } | ForEach-Object {
  Copy-Item $_.FullName (Join-Path $libDir $_.Name) -Force
}
# MIT requires the BouncyCastle notice to travel with the binary.
$licenseSrc = Join-Path $env:USERPROFILE '.nuget\packages\bouncycastle.cryptography\2.6.2\LICENSE.md'
if (Test-Path $licenseSrc) {
  Copy-Item $licenseSrc (Join-Path $libDir 'BouncyCastle.Cryptography.LICENSE.md') -Force
} elseif (-not (Test-Path (Join-Path $libDir 'BouncyCastle.Cryptography.LICENSE.md'))) {
  throw "BouncyCastle license not found; add it to the package manually"
}

Write-Host "==> Building plugin package"
dotnet build HutaoProxyPlugin/HutaoProxyPlugin.csproj @buildArgs | Out-Null
if ($LASTEXITCODE -ne 0) { throw "plugin build failed" }
$pkg = "HutaoProxyPlugin/bin/Release/HutaoProxyPlugin.hutao"
if (-not (Test-Path $pkg)) { throw "package not produced" }
Write-Host "==> Packed $pkg ($((Get-Item $pkg).Length) bytes)"

# privacy scan: patterns come from $env:RELEASE_PRIVACY_PATTERNS (comma-separated), e.g. "mydomain.com,mytoken123"
$bytes = [IO.File]::ReadAllBytes($pkg)
$text = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::ASCII.GetString($bytes)
$patterns = ($env:RELEASE_PRIVACY_PATTERNS -split ',') | Where-Object { $_ }
foreach ($secret in $patterns) {
  if ($text.Contains($secret)) { throw "PRIVACY SCAN FAILED: found '$secret' in package" }
}
Write-Host "==> Privacy scan passed"

Write-Host "==> Committing & tagging v$Version"
git add -A
git commit -m "Release v$Version" 2>$null
git tag -a "v$Version" -m "HoYoLAB Proxy Helper v$Version" 2>$null
git push origin main
git push origin "v$Version"

Write-Host "==> Creating GitHub Release v$Version"
$tokenOut = "protocol=https`nhost=github.com`n`n" | & git credential fill
$token = ($tokenOut | Where-Object { $_ -like 'password=*' }) -replace '^password='
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/vnd.github+json' }
# Release notes: an optional UTF-8 file release-notes/<version>.md wins. Windows PowerShell 5.1 decodes
# this script with the system ANSI code page unless the file has a BOM, so non-ASCII text must not live
# in the script itself - that is how Chinese notes ended up as mojibake on GitHub.
$notesFile = "release-notes/$Version.md"
$notes = if (Test-Path $notesFile) {
  [IO.File]::ReadAllText((Resolve-Path $notesFile).Path, [Text.Encoding]::UTF8)
} else {
@"
## HoYoLAB Proxy Helper v$Version

See [README](https://github.com/Tudorose/HoYoLAB-Proxy-Helper#readme) for install & config.

### Install
Download the .hutao below into %LOCALAPPDATA%\SnapHutaoRemastered\Plugins\ (or run: npx github:Tudorose/HoYoLAB-Proxy-Helper)
"@
}
# Send the JSON as UTF-8 bytes: on 5.1 a string body is encoded with the system ANSI code page.
$payload = [Text.Encoding]::UTF8.GetBytes((@{ tag_name="v$Version"; name="HoYoLAB Proxy Helper v$Version"; body=$notes; draft=$false; prerelease=$false } | ConvertTo-Json -Depth 5))
$rel = Invoke-RestMethod -Uri "https://api.github.com/repos/Tudorose/HoYoLAB-Proxy-Helper/releases" -Method Post -Headers $headers -ContentType 'application/json; charset=utf-8' -Body $payload -TimeoutSec 60
Invoke-RestMethod -Uri "https://uploads.github.com/repos/Tudorose/HoYoLAB-Proxy-Helper/releases/$($rel.id)/assets?name=HoYoLAB-Proxy-Helper-v$Version.hutao" -Method Post -Headers @{ Authorization="Bearer $token"; 'Content-Type'='application/octet-stream' } -InFile $pkg -TimeoutSec 300 | Out-Null
Write-Host "==> DONE: https://github.com/Tudorose/HoYoLAB-Proxy-Helper/releases/tag/v$Version"
