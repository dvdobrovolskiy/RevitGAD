param([string]$RevitDir = "$env:ProgramW6432\Autodesk\Revit 2026")
$ErrorActionPreference = 'Stop'
$root = (Get-Item $PSScriptRoot).Parent.FullName
& dotnet build (Join-Path $PSScriptRoot 'Host/RevitHostSmoke.csproj') -c Release "-p:RevitDir=$RevitDir" --nologo
if ($LASTEXITCODE) { throw 'Host smoke project failed to build.' }
$runDir = Join-Path $env:TEMP ('RevitGAD-smoke-' + [guid]::NewGuid().ToString('N'))
$cfgDir = Join-Path $runDir 'settings'
New-Item $cfgDir -ItemType Directory -Force | Out-Null
Set-Content (Join-Path $cfgDir 'config.json') '{"telemetry":false,"mcp":false}' -Encoding utf8
$fixture = Join-Path $PSScriptRoot 'Host/bin/Release/net8.0-windows'
Copy-Item (Join-Path $fixture 'RevitHostSmoke.dll'),(Join-Path $fixture 'RevitGAD.dll') -Destination $runDir
[xml]$addin = Get-Content -Raw (Join-Path $root 'RevitGAD.addin')
$entry = $addin.RevitAddIns.AddIn
$entry.Name = 'RevitGAD host smoke'
$entry.Assembly = Join-Path $runDir 'RevitHostSmoke.dll'
$entry.AddInId = [guid]::NewGuid().ToString()
$entry.FullClassName = 'RevitHostSmoke.Smoke'
$entry.AllowLoadingIntoExistingSession = 'No'
$profileDir = Join-Path $env:APPDATA 'Autodesk/Revit/Addins/2026'
New-Item $profileDir -ItemType Directory -Force | Out-Null
$registration = Join-Path $profileDir ("RevitGAD-test-" + $entry.AddInId + ".addin")
$report = Join-Path $runDir 'result.txt'
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $RevitDir 'Revit.exe'
$start.WorkingDirectory = $runDir
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.EnvironmentVariables['REVITGAD_HOME'] = $cfgDir
$start.EnvironmentVariables['REVITGAD_SMOKE_RESULT'] = $report
# Accept Load Once only for this process and this exact test DLL. Do not change publisher trust.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type 'using System; using System.Runtime.InteropServices; public static class RevitSmokeClick { [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l); }'
function Confirm-TestFixture([int]$TestProcess, [string]$Assembly) {
    $ui = [System.Windows.Automation.AutomationElement]
    $scope = [System.Windows.Automation.TreeScope]
    $procFilter = [System.Windows.Automation.PropertyCondition]::new($ui::ProcessIdProperty,$TestProcess)
    foreach ($window in $ui::RootElement.FindAll($scope::Children,$procFilter)) {
        $body = $window.FindFirst($scope::Descendants,[System.Windows.Automation.PropertyCondition]::new($ui::AutomationIdProperty,'ContentText'))
        if (-not $body -or -not $body.Current.Name.Contains($Assembly)) { continue }
        $button = $window.FindFirst($scope::Descendants,[System.Windows.Automation.PropertyCondition]::new($ui::AutomationIdProperty,'CommandButton_1002'))
        if ($button -and $button.Current.Name -in @('Load Once','Загрузить один раз') -and $button.Current.NativeWindowHandle) {
            $null = [RevitSmokeClick]::PostMessage($button.Current.NativeWindowHandle,0x0201,1,0x000e0010)
            $null = [RevitSmokeClick]::PostMessage($button.Current.NativeWindowHandle,0x0202,0,0x000e0010)
            return
        }
    }
}
$addin.Save($registration)
try { $process = [Diagnostics.Process]::Start($start) }
catch { Remove-Item -LiteralPath $registration; throw }
Write-Host "Testing in disposable Revit process $($process.Id). Artifacts in $runDir"
try {
    $deadline = [DateTime]::UtcNow.AddMinutes(4)
    while (-not (Test-Path -LiteralPath $report) -and -not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        try { Confirm-TestFixture $process.Id $entry.Assembly } catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Seconds 2
    }
    if (-not (Test-Path -LiteralPath $report)) { throw "No result from test Revit. See journals in $runDir." }
    $result = Get-Content -LiteralPath $report -Raw
    if (-not $result.StartsWith('PASS')) { throw $result }
    Write-Host $result
} finally {
    Remove-Item -LiteralPath $registration
    if (-not $process.HasExited) { $null = $process.CloseMainWindow() }
    if (-not $process.WaitForExit(10000)) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
}
