# Build, uninstall and reinstall the Phase 0 spike VSIX into SSMS 22 (closes SSMS first).
param([switch]$UninstallOnly, [switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$ide = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE'
$id = 'ResultsHistorySpike.7d2b0c1e-4f7a-4c55-9a43-2f1d6b8e9c10'
$proj = Join-Path $PSScriptRoot '..\spike\ResultsHistorySpike'
# SSMS 22 instance id: differs per machine, so read it from this machine's SSMS.isolation.ini.
$m = Select-String -Path "$ide\SSMS.isolation.ini" -Pattern '^InstallationID=(\w+)' | Select-Object -First 1
if (-not $m) { throw "No InstallationID in $ide\SSMS.isolation.ini; is SSMS 22 installed?" }
$instance = $m.Matches[0].Groups[1].Value
$logDir = Join-Path $env:TEMP 'rhspike-install'; New-Item -ItemType Directory -Force $logDir | Out-Null

# Close SSMS cleanly through DTE (discarding unsaved test-query edits) so it does not offer file recovery next time.
. "$PSScriptRoot\SsmsDte.ps1"
foreach ($proc in @(Get-Process ssms -ErrorAction SilentlyContinue)) {
  $dte = [RotHelper]::GetEntries('DTE')["!VisualStudio.DTE.18.0:$($proc.Id)"]
  if ($dte) {
    try { Invoke-Dte { $dte.Documents.CloseAll(2) } | Out-Null; Invoke-Dte { $dte.Quit() } | Out-Null } catch { "DTE quit failed: $($_.Exception.Message)" }
  } else { $proc.CloseMainWindow() | Out-Null }
}
for ($i = 0; $i -lt 20 -and (Get-Process ssms -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }
Get-Process ssms -ErrorAction SilentlyContinue | Stop-Process -Force

if (-not $NoBuild -and -not $UninstallOnly) {
  $env:PATH = "C:\Program Files\dotnet;$env:PATH"
  & 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe' "$proj\ResultsHistorySpike.csproj" /restore /p:Configuration=Release /v:minimal /nologo
  if ($LASTEXITCODE -ne 0) { throw "build failed" }
}

$p = Start-Process "$ide\VSIXInstaller.exe" -ArgumentList '/quiet', "/instanceIds:$instance", "/logFile:$logDir\uninstall.log", "/uninstall:$id" -Wait -PassThru
"uninstall exit: $($p.ExitCode)"
if ($UninstallOnly) { return }
$p = Start-Process "$ide\VSIXInstaller.exe" -ArgumentList '/quiet', "/instanceIds:$instance", "/logFile:$logDir\install.log", "$proj\bin\Release\net472\ResultsHistorySpike.vsix" -Wait -PassThru
"install exit: $($p.ExitCode)"
