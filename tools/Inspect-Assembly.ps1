# Reflection-only inspection of SSMS assemblies (no SSMS code is executed).
# Usage: .\Inspect-Assembly.ps1 -Assembly SQLEditors.dll -TypePattern 'Result|Execut' [-Members]
param(
  [Parameter(Mandatory)][string]$Assembly,
  [string]$TypePattern = '.',
  [string]$MemberPattern = '.',
  [switch]$Members
)
$root = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE'
$searchDirs = @($root, "$root\Extensions\Application", "$root\PublicAssemblies", "$root\PrivateAssemblies",
  "$root\CommonExtensions\Microsoft\Editor", "$root\CommonExtensions\Platform\Shell")
$searchDirs += Get-ChildItem "$root\CommonExtensions" -Directory -Recurse | ForEach-Object FullName

[AppDomain]::CurrentDomain.add_ReflectionOnlyAssemblyResolve({
  param($s, $e)
  $name = (New-Object Reflection.AssemblyName $e.Name).Name
  foreach ($d in $searchDirs) {
    $p = Join-Path $d "$name.dll"
    if (Test-Path $p) { return [Reflection.Assembly]::ReflectionOnlyLoadFrom($p) }
  }
  try { return [Reflection.Assembly]::ReflectionOnlyLoad($e.Name) } catch { return $null }
})

$path = if (Test-Path $Assembly) { $Assembly } else {
  $searchDirs | ForEach-Object { Join-Path $_ $Assembly } | Where-Object { Test-Path $_ } | Select-Object -First 1 }
$asm = [Reflection.Assembly]::ReflectionOnlyLoadFrom($path)
try { $types = $asm.GetTypes() } catch [Reflection.ReflectionTypeLoadException] { $types = $_.Exception.Types | Where-Object { $_ } }

$flags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static,DeclaredOnly'
foreach ($t in ($types | Where-Object { $_.FullName -match $TypePattern } | Sort-Object FullName)) {
  $vis = if ($t.IsPublic -or $t.IsNestedPublic) { 'public' } else { 'internal' }
  $base = try { $t.BaseType.FullName } catch { '?' }
  "{0} {1} : {2}" -f $vis, $t.FullName, $base
  if ($Members) {
    foreach ($m in $t.GetMembers($flags)) {
      if ($m.Name -notmatch $MemberPattern) { continue }
      $sig = try {
        switch ($m.MemberType) {
          'Field'    { "field  $($m.FieldType.Name) $($m.Name)" }
          'Property' { "prop   $($m.PropertyType.Name) $($m.Name)" }
          'Event'    { "event  $($m.EventHandlerType.FullName) $($m.Name)" }
          'Method'   { "method $($m.ReturnType.Name) $($m.Name)(" + (($m.GetParameters() | ForEach-Object { "$($_.ParameterType.Name) $($_.Name)" }) -join ', ') + ")" }
          default    { "$($m.MemberType) $($m.Name)" }
        }
      } catch { "$($m.MemberType) $($m.Name) <unresolved>" }
      "    $sig"
    }
  }
}
