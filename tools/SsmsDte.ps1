# Helpers to find SSMS's DTE automation object in the Running Object Table.
# Dot-source:  . C:\code\DAFFYRESULTS\tools\SsmsDte.ps1 ; $dte = Get-SsmsDte
if (-not ('RotHelper' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class RotHelper {
  [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int r, out IRunningObjectTable rot);
  [DllImport("ole32.dll")] static extern int CreateBindCtx(int r, out IBindCtx ctx);
  public static Dictionary<string, object> GetEntries(string filter) {
    var result = new Dictionary<string, object>();
    IRunningObjectTable rot; GetRunningObjectTable(0, out rot);
    IEnumMoniker e; rot.EnumRunning(out e);
    var m = new IMoniker[1];
    while (e.Next(1, m, IntPtr.Zero) == 0) {
      IBindCtx ctx; CreateBindCtx(0, out ctx);
      string name; m[0].GetDisplayName(ctx, null, out name);
      if (filter == null || name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) {
        object o; rot.GetObject(m[0], out o); result[name] = o;
      }
    }
    return result;
  }
}
'@
}

function Get-RotNames { [RotHelper]::GetEntries($null).Keys }

function Get-SsmsDte([int]$ProcessId) {
  $entries = [RotHelper]::GetEntries('DTE')
  foreach ($k in $entries.Keys) {
    if (-not $ProcessId -or $k -match ":$ProcessId$") { return $entries[$k] }
  }
}

# Retry wrapper: COM calls into a busy SSMS can be rejected (RPC_E_CALL_REJECTED).
function Invoke-Dte([scriptblock]$Script, [int]$Retries = 20) {
  for ($i = 0; $i -lt $Retries; $i++) {
    try { return & $Script } catch {
      if ($_.Exception.Message -match '0x8001010A|0x80010001|busy|rejected') { Start-Sleep -Milliseconds 500 } else { throw }
    }
  }
  throw "DTE call kept being rejected"
}
