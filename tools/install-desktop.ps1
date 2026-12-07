<#
.SYNOPSIS
  Copies the built unpacked extension over the copy Claude Desktop (Microsoft Store build) runs,
  then proves the installed program reports the repo's VERSION.

.DESCRIPTION
  Two things have gone wrong by hand: the installed copy sat six months behind the repo, and a
  copy made while Desktop was open updated manifest.json but not the locked exe, leaving the
  label and the program at different versions. This script refuses while the server is running
  and fails if the installed exe does not report VERSION afterwards.

  Build first: tools\pack-mcpb.ps1 (or build-release-artifacts.ps1) fills dist\clipmeta-unpacked.
  The extension must already be installed once through Desktop (Settings, Extensions, Advanced,
  Install Unpacked Extension); this only refreshes it, which keeps the clips-folder setting.
#>
param(
    # Where Desktop keeps the extension. The default is the Microsoft Store build's location.
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Claude-Data\claude_pzs8sxrjxfjjc\Claude Extensions\local.unpacked.peckworks-lab.clipmeta')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'dist\clipmeta-unpacked'
$version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim()

if (-not (Test-Path (Join-Path $source 'server\clipmetamcp.exe'))) { throw "Nothing built at $source. Run tools\pack-mcpb.ps1 first." }
if (-not (Test-Path $Target)) { throw "No installed extension at $Target. Install it once through Claude Desktop, or pass -Target." }
if (Get-Process clipmetamcp -ErrorAction SilentlyContinue) { throw 'clipmetamcp is running, so its exe is locked. Quit Claude Desktop (tray icon, Quit) and run this again.' }

Copy-Item (Join-Path $source '*') $Target -Recurse -Force

$installed = (& (Join-Path $Target 'server\clipmetamcp.exe') --version | Out-String).Trim()
if ($installed -notmatch [regex]::Escape($version)) { throw "Installed exe reports '$installed', expected $version." }
"Installed: $installed. Open Claude Desktop to load it."
