# Drives SSMS 22 through DTE for the Phase 0 spike. Dot-source it.
. "$PSScriptRoot\SsmsDte.ps1"
$Global:SsmsExe = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.exe'

function Start-SpikeSsms([string[]]$Files = @('C:\code\DAFFYRESULTS\testqueries\q1.sql'), [hashtable]$Env = @{}) {
  foreach ($k in $Env.Keys) { Set-Item "env:$k" $Env[$k] }
  $args = @('-S', 'localhost', '-d', 'RHTest', '-C', '-nosplash') + $Files
  $p = Start-Process $Global:SsmsExe -ArgumentList $args -PassThru
  foreach ($k in $Env.Keys) { Remove-Item "env:$k" }
  $Global:SsmsPid = $p.Id
  for ($i = 0; $i -lt 90; $i++) {
    Start-Sleep 1
    $Global:Dte = [RotHelper]::GetEntries('DTE')["!VisualStudio.DTE.18.0:$($p.Id)"]
    if ($Global:Dte) { try { $null = $Global:Dte.ActiveDocument; break } catch { } }
    if ($p.HasExited) { throw "SSMS exited (code $($p.ExitCode))" }
  }
  Start-Sleep 3
  $p
}

if (-not ('DteHelper' -as [type])) {
  $pa = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\PublicAssemblies'
  foreach ($a in 'Microsoft.VisualStudio.Interop.dll', 'envdte.dll', 'envdte80.dll') { [void][Reflection.Assembly]::LoadFrom("$pa\$a") }
  Add-Type -ReferencedAssemblies "$pa\envdte.dll", "$pa\envdte80.dll", 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\PublicAssemblies\Microsoft.VisualStudio.Interop.dll' -TypeDefinition @'
using System;
using System.Text;
public static class DteHelper {
  public static string PaneText(object dteObj, string paneName) {
    var dte = (EnvDTE80.DTE2)dteObj;
    foreach (EnvDTE.OutputWindowPane p in dte.ToolWindows.OutputWindow.OutputWindowPanes) {
      if (p.Name == paneName) {
        var td = p.TextDocument;
        return td.StartPoint.CreateEditPoint().GetText(td.EndPoint);
      }
    }
    return "<pane not found>";
  }
  public static string Windows(object dteObj) {
    var dte = (EnvDTE80.DTE2)dteObj; var sb = new StringBuilder();
    foreach (EnvDTE.Window w in dte.Windows) if (w.Visible) sb.AppendLine(w.Kind + " | " + w.Caption);
    return sb.ToString();
  }
  public static string Documents(object dteObj) {
    var dte = (EnvDTE80.DTE2)dteObj; var sb = new StringBuilder();
    foreach (EnvDTE.Document d in dte.Documents) sb.AppendLine(d.FullName + " | saved=" + d.Saved);
    return sb.ToString();
  }
  public static void ActivateDocument(object dteObj, string nameFragment) {
    var dte = (EnvDTE80.DTE2)dteObj;
    foreach (EnvDTE.Document d in dte.Documents)
      if (d.FullName.IndexOf(nameFragment, StringComparison.OrdinalIgnoreCase) >= 0) { d.Activate(); return; }
    throw new ArgumentException("no document matching " + nameFragment);
  }
  public static void ActivateWindow(object dteObj, string captionFragment) {
    var dte = (EnvDTE80.DTE2)dteObj;
    foreach (EnvDTE.Window w in dte.Windows)
      if (w.Visible && w.Caption.IndexOf(captionFragment, StringComparison.OrdinalIgnoreCase) >= 0) { w.Activate(); return; }
    throw new ArgumentException("no window matching " + captionFragment);
  }
  public static string ActiveWindowCaption(object dteObj) { return ((EnvDTE80.DTE2)dteObj).ActiveWindow.Caption; }
  public static string ToolWindowState(object dteObj, string captionPrefix) {
    foreach (EnvDTE.Window w in ((EnvDTE80.DTE2)dteObj).Windows)
      if (w.Caption.StartsWith(captionPrefix, StringComparison.OrdinalIgnoreCase)) return "visible=" + w.Visible + " caption='" + w.Caption + "'";
    return "not found";
  }
  public static void SetToolWindowLayout(object dteObj, string captionPrefix, string mode) {
    foreach (EnvDTE.Window w in ((EnvDTE80.DTE2)dteObj).Windows)
      if (w.Visible && w.Caption.StartsWith(captionPrefix, StringComparison.OrdinalIgnoreCase)) {
        if (mode == "autohide") w.AutoHides = true;
        else if (mode == "dock") { w.AutoHides = false; w.IsFloating = false; }
        else if (mode == "float") { w.AutoHides = false; w.IsFloating = true; }
        return;
      }
    throw new ArgumentException("no visible window " + captionPrefix);
  }
  public static void CloseToolWindow(object dteObj, string captionPrefix) {
    foreach (EnvDTE.Window w in ((EnvDTE80.DTE2)dteObj).Windows)
      if (w.Visible && w.Caption.StartsWith(captionPrefix, StringComparison.OrdinalIgnoreCase)) { w.Close(); return; }
    throw new ArgumentException("no visible window " + captionPrefix);
  }
}
'@
}

function Get-SpikeLog {
  try { Invoke-Dte { [DteHelper]::PaneText($Global:Dte, 'Results History Spike') } }
  catch { "<no spike pane: $($_.Exception.Message)>" }
}

function Get-RHLog {
  try { Invoke-Dte { [DteHelper]::PaneText($Global:Dte, 'Results History') } } catch { "<no pane: $($_.Exception.Message)>" }
}

# Dumps Results History state to its pane and returns only the newest STATE block.
function Get-RHState {
  $before = ([regex]::Matches((Get-RHLog), 'STATE ')).Count
  Invoke-SpikeCommand 'ResultsHistory.TestDumpState' | Out-Null
  for ($n = 0; $n -lt 20; $n++) {
    Start-Sleep -Milliseconds 300
    $log = Get-RHLog
    if (([regex]::Matches($log, 'STATE ')).Count -gt $before) { break }
  }
  $i = $log.LastIndexOf('STATE ')
  if ($i -ge 0) { $log.Substring($i).TrimEnd() } else { '<no state>' }
}

function Get-SsmsModal {
  Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
  $root = [Windows.Automation.AutomationElement]::RootElement
  $cond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $Global:SsmsPid)
  $top = $root.FindFirst([Windows.Automation.TreeScope]::Children, $cond)
  if (-not $top) { return '<no SSMS window>' }
  $w = $top.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Window)))
  if ($w) {
    $texts = $w.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_.Length -gt 15 }
    "MODAL '$($w.Current.Name)': $($texts | Select-Object -First 1)"
  } else { 'no modal dialog' }
}

function Invoke-SpikeCommand([string]$Name, [string]$CmdArgs = '') {
  Invoke-Dte { $Global:Dte.MainWindow.Activate() } | Out-Null
  Invoke-Dte { $Global:Dte.ActiveDocument.Activate() } | Out-Null
  Invoke-Dte { $Global:Dte.ExecuteCommand($Name, $CmdArgs) }
}

function Set-QueryText([string]$Sql) {
  $doc = Invoke-Dte { $Global:Dte.ActiveDocument }
  $td = $doc.Object('TextDocument')
  $ep = $td.StartPoint.CreateEditPoint()
  $ep.Delete($td.EndPoint)
  $ep.Insert($Sql)
}

function Invoke-Query([string]$Sql, [int]$WaitSeconds = 4) {
  if ($Sql) { Set-QueryText $Sql }
  Invoke-SpikeCommand 'Query.Execute'
  Start-Sleep $WaitSeconds
}

function Save-Screenshot([string]$Name) {
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $b = [Windows.Forms.SystemInformation]::VirtualScreen
  $bmp = New-Object Drawing.Bitmap $b.Width, $b.Height
  [Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.Left, $b.Top, 0, 0, $bmp.Size)
  $small = New-Object Drawing.Bitmap $bmp, ([int]($b.Width / 2)), ([int]($b.Height / 2))
  $f = Join-Path $env:SPIKE_SHOTS "$Name.png"
  $small.Save($f); $f
}


