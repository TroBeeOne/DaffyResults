# DaffyResults: Results History for SSMS 22

This extension keeps a read-only copy of each query's result sets in a dockable **Results History** window. Each result set gets its own tab with a close button (✕). Tabs belong to the query window they came from. They disappear when you close the tab or that query window. Nothing is written to disk unless you export to Excel or Parquet. (The Plan Viewer keeps WebView2's own browser settings in `%LOCALAPPDATA%\DaffyResults\WebView2`; no plans or results go there.)

SSMS does not officially support third-party extensions, and this extension reads non-public SSMS internals. All of those internals are named in `src\ResultsHistory\SsmsInternals.cs`. An SSMS update can stop it working; if SSMS internals it needs are missing, it turns itself off and SSMS keeps working.

## Quick install

You need SSMS 22 (64-bit). The extension installs for your Windows user only and needs no admin rights.

1. Download `ResultsHistory.vsix` from the **Releases** page.
2. **Close SSMS.**
3. Double-click `ResultsHistory.vsix`. The **VSIX Installer** opens and lists *SQL Server Management Studio 22*. Click **Install**, wait for it to finish, then click **Close**.
4. Start SSMS. In a query window, click the **Results History** (clock) button on the toolbar, next to *Results to Grid*, and run a query.

The extension isn't signed, so the installer shows its digital signature as *none*. That's expected.

**To update:** close SSMS and double-click the newer `.vsix`.

**To uninstall:** close SSMS and run the uninstall command below.

### Install from PowerShell instead

If double-clicking doesn't open the VSIX Installer, or doesn't list SSMS 22, use the installer that ships with SSMS. Close SSMS, then in PowerShell (no admin needed), from the folder holding the `.vsix`:

```powershell
$ide = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE'
$id  = (Select-String "$ide\SSMS.isolation.ini" -Pattern '^InstallationID=(\w+)').Matches[0].Groups[1].Value
& "$ide\VSIXInstaller.exe" /instanceIds:$id "$PWD\ResultsHistory.vsix"
```

To uninstall the same way:

```powershell
& "$ide\VSIXInstaller.exe" /instanceIds:$id /uninstall:ResultsHistory.SSMS.4b6f2a90-3d1e-4c7b-a5f8-1e2d3c4b5a69
```

The second line reads your SSMS instance ID, which is different on every machine. Add `/quiet` to skip the installer window.

If SSMS ever won't start properly after installing, see [Manual removal](#manual-removal-if-ssms-will-not-start).

---

The rest of this README is for building from source and for details.

## Requirements

- SSMS 22 (tested with 22.12.1, built on the Visual Studio 2026 shell), x64.
- Plan Viewer only: the Microsoft Edge WebView2 Runtime, which Windows 11 and current Windows 10 include.
- To build: Visual Studio 2026 with the "Visual Studio extension development" workload, plus the .NET SDK (installed with it). SSMS 22 must be installed too: the build refers to a few of its assemblies.

## Build

```powershell
$env:PATH = "C:\Program Files\dotnet;$env:PATH"
& 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe' `
    src\ResultsHistory\ResultsHistory.csproj /restore /p:Configuration=Release
```

Output: `src\ResultsHistory\bin\Release\net472\ResultsHistory.vsix`

## Install / uninstall from source (scripted)

```powershell
tools\Install-ResultsHistory.ps1              # build + install (replaces an older copy)
tools\Install-ResultsHistory.ps1 -NoBuild     # install the VSIX that is already built
tools\Install-ResultsHistory.ps1 -Uninstall   # remove it
```

The script closes SSMS first. It **refuses** to do that if any open document has unsaved changes, and lists them. Save or close them and run it again, or pass `-DiscardUnsaved` to throw the changes away.

To install a build by hand, use the PowerShell commands in [Quick install](#install-from-powershell-instead) with `src\ResultsHistory\bin\Release\net472\ResultsHistory.vsix`. `<instanceId>` below means the `InstallationID` value in `C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.isolation.ini`.

**Where it is installed:** per user, under
`%LOCALAPPDATA%\Microsoft\SSMS\22.0_<instanceId>\Extensions\<random folder>\`
That folder holds `ResultsHistory.dll`, `Sylvan.Data.Excel.dll`, `Sylvan.Data.Csv.dll`, the Parquet libraries (`Parquet.dll` and the few small libraries it uses, listed under Third-party software), `ResultsHistory.pkgdef` and the manifest. No SSMS program files are changed.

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
   - **Copy Results as HTML Table (first 500 rows):** pastes as a real table into Outlook, Word or Teams, with a header row and number columns right-aligned. When the result has more rows, a caption says "Result N: first 500 of N rows". Cells longer than 1,000 characters end in "…". Plain-text programs (Notepad, code editors, web forms) get the HTML markup itself, one table row per line.
   - **Export to Excel → This Result… / All Results for This Query Window…:** saves an .xlsx file you choose, one sheet per result ("Result 1", "Result 2", …). Numbers and dates (`date`, `datetime`, `datetime2`, `smalldatetime`) become real Excel numbers and dates; everything else is text. A column stays text if any value would not convert cleanly, for example ids longer than Excel's 15 digits. NULLs are empty cells in number and date columns. Values longer than Excel's 32,767-character cell limit are cut. Exporting is the only time Results History writes result data to disk, and only to the file you pick.
   - **Close**
   - **Close All:** closes every tab of that query window.

   Every copy includes a header row. Tab and pipe values are copied as-is, the way SSMS's own copy works.
5. Close a single tab with its ✕.
6. **Compact view.** Like SSMS, every value stays on one line: line breaks and tabs show as spaces, and values longer than 250 characters end in "…". Binary values show their first 64 bytes as hex, then the total size. Only the display is shortened; the full value is kept.
7. **Full values.** XML and JSON values, and any value that is shortened or has line breaks, look like links. Click one to open it in a read-only viewer: XML and JSON are indented, binary is shown as a hex dump. The viewer has **Copy** and a **Wrap** toggle; Esc closes it. Viewers close when the history is cleared.
8. **Ctrl+C** copies the selected cells with their full values. One cell is copied exactly, line breaks included. Several cells are copied as tab-separated rows, with line breaks inside values turned into spaces so the rows paste cleanly.

9. **Search** (magnifying glass at the right end of the tab row, or **F3**) searches the full values of the selected tab only. Type to search; **Enter** or **F3** goes to the next match, **Shift+Enter** or **Shift+F3** to the previous one, **Esc** closes. The count shows "3 of 41". The gear button has options: **Match case**, **Whole cell only**, **Show only matching rows**, and **Search in** one column or all. Row numbers keep their original values while filtered or sorted. Closing the search removes the filter.

10. **Load Excel, CSV or Parquet into Temp Tables** (the Excel button right after the Results History button, also under **Query → Results To**). Drop a file on the dialog, or click **Browse…**. Each sheet of an Excel workbook (`.xlsx`, `.xlsm`, `.xlsb`, `.xls`) becomes one temp table; a CSV file (`.csv`, `.tsv`, `.txt`) becomes one; Parquet becomes one (see below). The dialog lists each table's name, row and column counts, and the SQL type picked for every column. Untick sheets you don't want and rename tables as needed, then click **Create temp tables**. Query them in the same window, for example `SELECT TOP (10) * FROM #Customers;`.
    - **Only local temp tables.** Names must start with a single `#`. Real tables and global `##` temp tables are refused. The tables belong to that query window's session and disappear when it disconnects or closes. Even read-only logins can create temp tables.
    - **Types** come from every value in the column, not a sample: `int`/`bigint`, `float` (Excel numbers), `decimal(p,s)` (CSV numbers), `date`, `datetime2(3)`, `time(3)` (Excel), `bit`, and otherwise `nvarchar(n)` sized to the longest value (`nvarchar(max)` past 4,000). A column that mixes kinds is text. In CSV files, values with leading zeros (ZIP codes, ids) stay text, and dates must be `yyyy-MM-dd[ HH:mm:ss]` or this PC's short date format.
    - **Headers:** the first non-blank row is the header when all of it is text; otherwise the columns are named `column_A…` (Excel) or `column_1…` (CSV). Hidden sheets are skipped, and so are sheets not laid out as a single table, such as a title above a wider table. The dialog says why.
    - The window must be connected, idle and have **no open transaction** (commit or roll back first). If a name already exists in the session, the dialog says so; tick **Replace temp tables that already exist** to drop and recreate it.
    - Excel and CSV files are read into memory (up to 200 MB) and loaded with SQL Server bulk copy over the window's own connection. Nothing is written to disk. While loading, SSMS waits; **Cancel** stops it, and a half-loaded table is dropped.
    - **Parquet** (`.parquet`): load **one file**, **several files** picked together in **Browse…** (or dropped together), or a **folder** (click **Folder…**, or drop the folder). Several files or a folder become **one table**, which is how tools such as Spark, Databricks, Hive, DuckDB and Polars split a table into part files.
        - A folder is searched with its subfolders. Files and folders starting with `_` or `.` are skipped (`_SUCCESS`, `.crc` checksums, `_temporary`).
        - **Partition folders** named `key=value` (`year=2026\month=12\`) become columns: whole numbers as `int`/`bigint`, `yyyy-MM-dd` as `date`, anything else as text. `__HIVE_DEFAULT_PARTITION__` becomes NULL.
        - **Types come from the files' schema**: `bit`, `tinyint`/`smallint`/`int`/`bigint` (unsigned 64-bit as `decimal(20,0)`), `real`, `float`, `decimal(p,s)`, `date`, `datetime2` (precision from the file), `time`, `uniqueidentifier`, `nvarchar` and `varbinary`. Timestamps the file marks as UTC are loaded as UTC, without conversion to local time; the dialog says so.
        - **Text widths:** text and binary columns are read once first to size them like the CSV import does. Unticking **Size Parquet text columns from the data** skips that read and uses `nvarchar(max)`/`varbinary(max)`, but `max` columns bulk-load several times more slowly, so it is rarely faster overall.
        - **Files that differ:** columns are matched by name. A column missing from some files is NULL in their rows, and compatible types widen (for example `int` in older files and `bigint` in newer ones gives `bigint`). If the same column is text in one file and a number in another, the dialog says which files and nothing is loaded.
        - **Nested columns** (lists, structs, maps) are left out; the dialog lists them. Everything else loads.
        - **Compression:** Snappy, Gzip, Zstd and uncompressed files. LZ4, Brotli and LZO files are refused with a message.
        - **Encodings:** delta-encoded dates, timestamps, times and decimals (`DELTA_BINARY_PACKED`, which writers such as Spark use with Parquet v2 pages) load since 0.6.1.
        - **Delta Lake and Iceberg folders are refused.** Their folders also hold Parquet files that are no longer part of the table, so loading the files would give wrong rows. Export them to plain Parquet first.
        - Parquet is read from disk as it loads, about one row group at a time, so there is no file size limit. The tables live in `tempdb`, so mind its size for very large loads.

11. **Execution plans.** Turn on **Include Actual Execution Plan** (Ctrl+M) or use **Display Estimated Execution Plan** (Ctrl+L) as usual. Results History keeps each run's plan with that run's tabs, so an older tab still opens its own plan after SSMS has moved on to newer runs.
    - Tabs whose run had a plan show an **Execution Plan** button at the right of the line above the grid (also **Open Execution Plan** on the tab's right-click menu). Runs without a plan have no button.
    - A run that produced a plan but no result sets (an estimated plan, an `UPDATE` with the actual plan on, or a *Results to Text* run) gets a **Plan N** tab with an **Open Execution Plan** button and the query that ran.
    - The **Plan Viewer** opens as a large floating window (80% of the SSMS window the first time in a session). Drag it to another monitor, or dock it with **Window → Dock as Tabbed Document**. One viewer is reused for every plan you open.
    - It reads like a flow: tables at the top, rows flowing down to the result, with steps named in plain words ("Scan #orders", "Inner join", "Sort, keep top N"). The left panel ranks **where the time goes** (or the estimated cost, for estimated plans) and lists **things to look at**: large scans, key lookups, spills to tempdb, row estimates that are far off, implicit conversions in predicates, missing join predicates or statistics, memory grants, and missing-index suggestions (with a copyable script). Click a step to highlight where its rows come from and where they go; **Slowest path** (H) highlights the chain of steps holding most of the time. Find, filters, zoom (wheel), pan (drag), a minimap and **Fit** (F) help with large plans.
    - Time per step in actual plans is approximate: SQL Server reports each step's time including its inputs, and the viewer subtracts them.
    - When a run returned several result sets, the viewer opens on the query that produced the tab you clicked when it can tell (the batch's `SELECT`s line up with its result sets); otherwise on the busiest query. All of the batch's queries are in the picker.
    - The viewer uses the Microsoft Edge WebView2 runtime that SSMS already uses (built into Windows 11 and current Windows 10). It starts when you open a plan, uses about 110 MB while open, and stops completely when you close the viewer. The page comes from the extension's own folder and cannot load anything from the network. Plans stay in memory: WebView2 runs in private mode, and its settings folder (`%LOCALAPPDATA%\DaffyResults\WebView2`, a few MB) holds browser settings only, never plans or results.
    - Plans count toward the history memory limit (one copy per run) and go away with their tabs.

12. **Export a table as Parquet.** In **Object Explorer**, right-click a table and choose **Export as Parquet…**. It writes the whole table to one `.parquet` file.
    - **Nothing is read until you confirm.** A window shows the server, database and table, the approximate size (from SQL Server's metadata), the columns that will be converted, and the file you choose. **Cancel** is the default button. Tables of 10 million rows or 5 GB and up get a stronger warning.
    - It reads the table over its own connection, with the same login as Object Explorer. SSMS waits while it runs; **Cancel** stops it. The file gets its name only when it is complete, so a cancelled or failed export leaves nothing behind and doesn't touch a file it would have replaced.
    - **Exact:** whole numbers, `decimal`/`numeric` and `money` (with their precision and scale), `real`, `float`, `bit`, `date`, `datetime`, text and binary.
    - **Converted:** `datetime2(7)` and `time(7)` are cut to microseconds; `datetimeoffset` becomes a UTC timestamp; `uniqueidentifier`, `xml`, `hierarchyid`, `geography`, `geometry`, `sql_variant` and `json` become text. Other CLR types are left out.
    - **Decimals:** a value with more than about 28 digits, or a column with more than 28 decimal places, stops the export rather than being rounded.
    - Rows that other sessions change during the export may be only partly captured.

Results History only has what SSMS kept: SSMS cuts non-XML values at 65,535 characters and XML at 2 MB by default (**Tools → Options → Query Results → SQL Server → Results to Grid → Maximum characters retrieved**).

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
| Memory ceiling, all windows | about 512 MB (estimated), oldest tabs dropped first |
| Memory per result set | about 128 MB (estimated). Copying stops there and the tab says "TRUNCATED … (memory limit 128 MB per result)". |
| Characters shown per value | 250 (compact view; the full value is kept) |
| UI-thread copy budget per run | 100 ms. The rest is copied in the background. |
| Execution plan kept per run | up to about 64 MB (estimated); larger plans are not kept, SSMS still shows them |
| Parquet export memory | one row group at a time: 250,000 rows or about 64 MB, whichever comes first |

## Diagnostics

Diagnostics go to **View → Output → "Results History"**: lifecycle events and errors only. Result data and connection strings are never logged.

Test hooks (`ResultsHistory.TestFailCaptures`, `TestSlowCopy`, `TestDumpState`, `TestCloseFirstTab`, `TestExport`, `TestSearch`, `TestImportExcel`, `TestShowPlan`, `TestParquetExport`) only work when SSMS is started with the environment variable `RESULTSHISTORY_TESTHOOKS=1`. `tools\SpikeDriver.ps1` drives SSMS through DTE for the acceptance tests.

## License

Copyright (c) 2026 TroBeeOne. Released under the [MIT License](LICENSE). The license is also included in the VSIX, and the installer shows it.

## Third-party software

Excel export and Excel loading use [Sylvan.Data.Excel](https://github.com/MarkPflug/Sylvan.Data.Excel) 0.5.8, and CSV loading uses [Sylvan.Data.Csv](https://github.com/MarkPflug/Sylvan) 1.4.4, both by Mark Pflug, MIT License. `Sylvan.Data.Excel.dll` and `Sylvan.Data.Csv.dll` ship inside the VSIX next to `ResultsHistory.dll`; they have no other dependencies.

Parquet loading and export use [Parquet.Net](https://www.nuget.org/packages/Parquet.Net/5.4.0) 5.4.0 (MIT) and, for compression, IronCompress 1.7.0 (Apache-2.0; only its managed code, its native library is not shipped), [Snappier](https://github.com/brantburnett/Snappier) 1.3.3 (BSD-3-Clause) and [ZstdSharp](https://github.com/oleg-st/ZstdSharp) 0.8.6 (MIT), plus Microsoft's Microsoft.IO.RecyclableMemoryStream, System.Linq.AsyncEnumerable and Microsoft.Bcl.Memory (MIT). All are managed code and ship inside the VSIX. The framework libraries they need (System.Memory, System.Text.Json and others) are not shipped: SSMS already has them.

The full license texts are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is also included in the VSIX and installed with the extension.

## Repository layout

| Path | What |
|---|---|
| `src\ResultsHistory\` | The extension (Phase 1) |
| `spike\ResultsHistorySpike\` | Phase 0 discovery extension (not installed) |
| `tools\` | Install, test-driver and assembly-inspection scripts |
