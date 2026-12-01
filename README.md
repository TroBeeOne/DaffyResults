# Results History for SSMS 22 (proof of concept)

This extension keeps a read-only copy of each query's result sets in a dockable **Results History** window. Each result set gets its own tab with a close button (✕). Tabs belong to the query window they came from. They disappear when you close the tab or that query window. Nothing is written to disk.

SSMS does not officially support third-party extensions, and this extension reads non-public SSMS internals. All of those internals are named in `src\ResultsHistory\SsmsInternals.cs`.

## Requirements

- SSMS 22 (tested with 22.12.1, built on the Visual Studio 2026 shell), x64.
- To build: Visual Studio 2026 with the "Visual Studio extension development" workload, plus the .NET SDK (installed with it).

## Build

```powershell
$env:PATH = "C:\Program Files\dotnet;$env:PATH"
& 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe' `
    src\ResultsHistory\ResultsHistory.csproj /restore /p:Configuration=Release
```

Output: `src\ResultsHistory\bin\Release\net472\ResultsHistory.vsix`

## Install / uninstall (scripted)

```powershell
tools\Install-ResultsHistory.ps1              # build + install (replaces an older copy)
tools\Install-ResultsHistory.ps1 -NoBuild     # install the VSIX that is already built
tools\Install-ResultsHistory.ps1 -Uninstall   # remove it
```

The script closes SSMS first. It **refuses** to do that if any open document has unsaved changes, and lists them. Save or close them and run it again, or pass `-DiscardUnsaved` to throw the changes away.

## Install / uninstall (by hand)

SSMS must be closed. `<instanceId>` below is your SSMS instance ID. It is different on every machine: find it as `InstallationID` in `C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.isolation.ini`. The install script reads it from there automatically.

```
"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe" /instanceIds:<instanceId> src\ResultsHistory\bin\Release\net472\ResultsHistory.vsix

"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe" /instanceIds:<instanceId> /uninstall:ResultsHistory.SSMS.4b6f2a90-3d1e-4c7b-a5f8-1e2d3c4b5a69
```

**Where it is installed:** per user, under
`%LOCALAPPDATA%\Microsoft\SSMS\22.0_<instanceId>\Extensions\<random folder>\`
That folder holds `ResultsHistory.dll`, `ResultsHistory.pkgdef` and the manifest. No SSMS program files are changed.

## Manual removal if SSMS will not start

1. Close SSMS. Check Task Manager that `SSMS.exe` is gone.
2. Delete the extension's folder. It is the folder under `%LOCALAPPDATA%\Microsoft\SSMS\22.0_<instanceId>\Extensions\` that contains `ResultsHistory.dll`.
3. Run `"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.exe" -updateConfiguration` once. **This step matters.** Without it SSMS still has the package cached and shows "package did not load correctly" at startup.
4. Start SSMS normally.

SSMS 22 has **no** `/safemode` switch. It rejects it as an unknown switch.

## Using it

1. Open a query window.
2. Turn history on for that window with the **Results History** (clock) button. It is on the SQL Editor toolbar right after *Results to Text / Grid / File*, and also under **Query → Results To**. The setting is per window and off by default.
3. Run queries as usual. SSMS shows its normal results. The Results History window (**View → Results History**) adds one tab per result set, named **Result 1, Result 2, …** (numbered per query window). The line above each grid shows the run, which result of that run it is, the time, the row count (or a TRUNCATED note) and the start of the query. The grid numbers its rows like SSMS. Newest tabs go last and are selected automatically.
4. **Right-click a tab** for these options:
   - **Copy Query Used:** the exact text that was executed. When the run returned more than one result set, the copy starts with a `--Batch SQL Run--` line.
   - **Copy Results (Tab-separated):** pastes into Excel.
   - **Copy Results (Comma-separated):** CSV. Values containing a comma, quote or line break are quoted, and quotes are doubled.
   - **Copy Results (Pipe-separated)**
   - **Close**
   - **Close All:** closes every tab of that query window.

   Every copy includes a header row. Tab and pipe values are copied as-is, the way SSMS's own copy works.
5. Close a single tab with its ✕.

**Closing the Results History window (its ✕) clears all captured history from memory, for every query window.** History stays on for each query window, so the next captured run reopens the window starting again at Result 1, without taking focus from your query window. To stop that, turn history off for the query window.

SSMS never reopens the Results History window at startup, even if it was open when SSMS was last closed. It appears only when you turn history on for a query window, or when a run is captured.

Moving the window around doesn't clear anything. That covers pinning it to auto-hide, letting it slide in and out, floating it (drag its title bar, or use **Window → Float**, which works across monitors), docking it again, and putting another tab in front of it.

The window's title shows which query window's history you're looking at: `Results History - <query window>`. Colours follow the SSMS theme (Light, Dark or Blue).

The window shows the tabs of the **last active query window**. Switching query windows switches the tabs. Clicking into the history window, Object Explorer or other non-query documents does not change what is shown.

Only *Results to Grid* runs are captured. A *Results to Text* or *Results to File* run shows a one-line note instead.

## Turning it off

- **Per window:** click the Results History toolbar button again.
- **Everything (kill switch):** **Tools → Results History Enabled**, or **Tools → Options → Results History → General → Enabled**. This takes effect immediately, with no restart. When off, the extension removes all its hooks on SSMS, captures nothing, and its window is empty.
- The extension also **turns itself off** for the session after 3 capture failures in a row. It shows one info bar, and SSMS keeps working. Restart SSMS to try again.

## Limits

All limits live in `src\ResultsHistory\Limits.cs`:

| Limit | Default |
|---|---|
| Rows kept per result set | 10,000. Beyond that the tab says "Truncated: showing the first 10,000 of N rows". |
| Tabs per query window | 50, oldest dropped first |
| Memory ceiling, all windows | about 256 MB (estimated), oldest tabs dropped first |
| UI-thread copy budget per run | 100 ms. The rest is copied in the background. |

## Diagnostics

Diagnostics go to **View → Output → "Results History"**: lifecycle events and errors only. Result data and connection strings are never logged.

Test hooks (`ResultsHistory.TestFailCaptures`, `TestSlowCopy`, `TestDumpState`, `TestCloseFirstTab`) only work when SSMS is started with the environment variable `RESULTSHISTORY_TESTHOOKS=1`. `tools\SpikeDriver.ps1` drives SSMS through DTE for the acceptance tests.

## Repository layout

| Path | What |
|---|---|
| `src\ResultsHistory\` | The extension (Phase 1) |
| `spike\ResultsHistorySpike\` | Phase 0 discovery extension (not installed) |
| `tools\` | Install, test-driver and assembly-inspection scripts |
