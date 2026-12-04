[CmdletBinding()]
param([string]$AddinsRoot = "$env:APPDATA\Autodesk\Revit\Addins\2026")
$ErrorActionPreference = 'Stop'
$dll = Join-Path $PSScriptRoot 'RevitGAD.dll'
if (-not (Test-Path -LiteralPath $dll)) { $dll = Join-Path $PSScriptRoot 'bin\Release\net8.0-windows\RevitGAD.dll' }
if (-not (Test-Path -LiteralPath $dll)) { throw 'Build RevitGAD in Release or use the release ZIP.' }
$addinDir = [IO.Path]::GetFullPath($AddinsRoot)
$version = [Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3)
$hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.Substring(0,12)
$assemblies = Join-Path $addinDir "RevitGAD\$version-$hash"
New-Item $assemblies -ItemType Directory -Force | Out-Null
$installed = Join-Path $assemblies 'RevitGAD.dll'
if (-not (Test-Path -LiteralPath $installed)) { Copy-Item -LiteralPath $dll -Destination $installed }
if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $dll).Hash) { throw 'Installed assembly failed verification.' }
[xml]$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'RevitGAD.addin') -Raw
$manifest.RevitAddIns.AddIn.Assembly = $installed
$destination = Join-Path $addinDir 'RevitGAD.addin'
$stage = Join-Path $addinDir ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    $manifest.Save($stage)
    Move-Item -LiteralPath $stage -Destination $destination -Force
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage }
}
Write-Host "Registered RevitGAD $version for the next Revit 2026 start. Open Add-Ins > RevitGAD Chat."

