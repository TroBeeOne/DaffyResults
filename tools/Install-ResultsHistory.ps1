# Build and (re)install, or uninstall, the Results History extension for SSMS 22 (current user).
#   .\Install-ResultsHistory.ps1              build + install (replaces an older copy)
#   .\Install-ResultsHistory.ps1 -NoBuild     install the existing VSIX
#   .\Install-ResultsHistory.ps1 -Uninstall   remove it
# SSMS must be closed. If it is running, the script closes it, but REFUSES when any open document has unsaved
# changes (save or close them first), unless -DiscardUnsaved is given.
param([switch]$Uninstall, [switch]$NoBuild, [switch]$DiscardUnsaved)
$ErrorActionPreference = 'Stop'
$ide = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE'
# SSMS 22 instance id: differs per machine, so read it from this machine's SSMS.isolation.ini.
$m = Select-String -Path "$ide\SSMS.isolation.ini" -Pattern '^InstallationID=(\w+)' | Select-Object -First 1
if (-not $m) { throw "No InstallationID in $ide\SSMS.isolation.ini; is SSMS 22 installed?" }
$instance = $m.Matches[0].Groups[1].Value
$id = 'ResultsHistory.SSMS.4b6f2a90-3d1e-4c7b-a5f8-1e2d3c4b5a69'
$proj = Join-Path $PSScriptRoot '..\src\ResultsHistory'
$logDir = Join-Path $env:TEMP 'resultshistory-install'; New-Item -ItemType Directory -Force $logDir | Out-Null

if (Get-Process ssms -ErrorAction SilentlyContinue) {
  . "$PSScriptRoot\SsmsDte.ps1"
  $dtes = @(Get-Process ssms | ForEach-Object { [RotHelper]::GetEntries('DTE')["!VisualStudio.DTE.18.0:$($_.Id)"] } | Where-Object { $_ })
  if (-not $DiscardUnsaved) {
    $unsaved = foreach ($d in $dtes) { try { foreach ($doc in $d.Documents) { if (-not $doc.Saved) { $doc.FullName } } } catch { 'unknown (SSMS busy or showing a dialog)' } }
    if ($unsaved) { throw "SSMS has unsaved documents; save or close them first (or use -DiscardUnsaved):`n  $($unsaved -join "`n  ")" }
  }
  foreach ($proc in @(Get-Process ssms)) {
    $dte = [RotHelper]::GetEntries('DTE')["!VisualStudio.DTE.18.0:$($proc.Id)"]
    try { if ($dte) { $dte.Documents.CloseAll(2); $dte.Quit() } else { $proc.CloseMainWindow() | Out-Null } } catch { }
  }
  for ($i = 0; $i -lt 30 -and (Get-Process ssms -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }
  if (Get-Process ssms -ErrorAction SilentlyContinue) { throw "SSMS is still running; close it and retry." }
}

if (-not $Uninstall -and -not $NoBuild) {
  $env:PATH = "C:\Program Files\dotnet;$env:PATH"
  & 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe' "$proj\ResultsHistory.csproj" /restore /p:Configuration=Release /v:minimal /nologo
  if ($LASTEXITCODE -ne 0) { throw "build failed" }
}

$p = Start-Process "$ide\VSIXInstaller.exe" -ArgumentList '/quiet', "/instanceIds:$instance", "/logFile:$logDir\uninstall.log", "/uninstall:$id" -Wait -PassThru
"uninstall exit code: $($p.ExitCode) (non-zero is normal if it was not installed)"
if ($Uninstall) { return }

$vsix = Resolve-Path "$proj\bin\Release\net472\ResultsHistory.vsix"
$p = Start-Process "$ide\VSIXInstaller.exe" -ArgumentList '/quiet', "/instanceIds:$instance", "/logFile:$logDir\install.log", "`"$vsix`"" -Wait -PassThru
"install exit code: $($p.ExitCode)"
if ($p.ExitCode -ne 0) { Get-Content "$logDir\install.log" -Tail 20; throw "install failed" }
