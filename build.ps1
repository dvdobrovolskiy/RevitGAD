[CmdletBinding()]
param([string]$RevitDir = "$env:ProgramW6432\Autodesk\Revit 2026")
$ErrorActionPreference = 'Stop'
& dotnet build (Join-Path $PSScriptRoot 'RevitGAD.csproj') -c Release "-p:RevitDir=$RevitDir" --nologo
if ($LASTEXITCODE) { throw 'RevitGAD build failed.' }
$dll = Join-Path $PSScriptRoot 'bin\Release\net8.0-windows\RevitGAD.dll'
$version = [Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3)
$dist = Join-Path $PSScriptRoot 'dist'
New-Item $dist -ItemType Directory -Force | Out-Null
$zip = Join-Path $dist "RevitGAD-$version-Revit2026.zip"
$files = @($dll) + @('install.ps1','RevitGAD.addin','README.md','LICENSE' | ForEach-Object {Join-Path $PSScriptRoot $_})
Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
Write-Host $zip
$compiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (Test-Path -LiteralPath $compiler) {
    $buildFolder = "$version-" + (Get-FileHash -LiteralPath $dll).Hash.Substring(0,12)
    [xml]$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'RevitGAD.addin') -Raw
    $manifest.RevitAddIns.AddIn.Assembly = "RevitGAD\$buildFolder\RevitGAD.dll"
    $stage = Join-Path $PSScriptRoot 'obj\installer'
    New-Item $stage -ItemType Directory -Force | Out-Null
    $manifest.Save((Join-Path $stage 'RevitGAD.addin'))
    & $compiler /Qp "/DProductVersion=$version" "/DBuildFolder=$buildFolder" (Join-Path $PSScriptRoot 'Installer.iss')
    if ($LASTEXITCODE) { throw 'Windows installer compilation failed.' }
    Write-Host (Join-Path $dist 'RevitGADSetup.exe')
}

