using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ResultsHistory
{
    internal enum CopyState { Complete, Loading, Stopped, Failed }

    /// <summary>How a column is displayed (and later exported). Derived from SQL Server's type name.</summary>
    internal enum ColumnKind { Text, Xml, Json, Binary, Number, Date, Bool, Other }

    internal static class ColumnKinds
    {
        public static ColumnKind FromServerType(string t)
        {
            switch ((t ?? "").Trim().ToLowerInvariant())
            {
                case "xml": return ColumnKind.Xml;
                case "json": return ColumnKind.Json;
                case "binary": case "varbinary": case "image": case "timestamp": case "rowversion": return ColumnKind.Binary;
                case "tinyint": case "smallint": case "int": case "bigint": case "decimal": case "numeric":
                case "money": case "smallmoney": case "float": case "real": return ColumnKind.Number;
                case "date": case "datetime": case "datetime2": case "smalldatetime": case "datetimeoffset": case "time": return ColumnKind.Date;
                case "bit": return ColumnKind.Bool;
                case "char": case "varchar": case "nchar": case "nvarchar": case "text": case "ntext": case "sysname": case "": return ColumnKind.Text;
                default: return ColumnKind.Other;
            }
        }
    }

    /// <summary>The execution plan SSMS showed for one run (shared by all of that run's tabs). In memory only.</summary>
    internal sealed class RunPlan
    {
        public string Xml { get; }
        public bool Actual { get; }
        public RunPlan(string xml) { Xml = xml; Actual = xml.IndexOf("<RunTimeInformation", StringComparison.Ordinal) >= 0; }
        public long Bytes => (long)Xml.Length * 2;
        public string Kind => Actual ? "actual" : "estimated";
    }

    /// <summary>One captured result set. Read-only snapshot held in memory only. Mutated only on the UI thread.</summary>
    internal sealed class HistoryTab
    {
        private static long _nextSeq;

        public long Seq { get; } = System.Threading.Interlocked.Increment(ref _nextSeq);
        public WindowHistory Owner { get; }
        /// <summary>Per-window tab number shown as "Result N" (never reused within a window).</summary>
        public int Number { get; }
        /// <summary>The full text SSMS executed (selection or whole script). In memory only.</summary>
        public string QueryText { get; }
        public int Run { get; }
        public int ResultNumber { get; }
        public int ResultsInRun { get; }
        public DateTime RunTime { get; }
        public string QueryHint { get; }
        public string[] Columns { get; }
        /// <summary>SQL Server type name per column ("" when SSMS did not say).</summary>
        public string[] ColumnTypes { get; }
        public ColumnKind[] Kinds { get; }
        public long TotalRows { get; }
        /// <summary>Copying stopped at Limits.MaxBytesPerResultSet.</summary>
        public bool MemoryLimited { get; set; }
        public List<string[]> Rows { get; } = new List<string[]>();
        public CopyState State { get; set; } = CopyState.Complete;
        public string StateDetail { get; set; }
        public long EstimatedBytes { get; private set; }
        public int Version { get; private set; }

        /// <summary>This run's execution plan, or null when the run had none.</summary>
        public RunPlan Plan { get; private set; }
        /// <summary>A run that produced a plan but no result sets (Display Estimated Plan, or UPDATE with the actual plan).</summary>
        public bool IsPlanOnly => Columns.Length == 0;

        /// <summary>Attach the run's plan. Its memory is counted once per run (on the tab that is told to count it).</summary>
        public void AttachPlan(RunPlan plan, bool countMemory)
        {
            Plan = plan;
            if (plan != null && countMemory) EstimatedBytes += plan.Bytes;
        }

        /// <summary>Background copy still running for this tab (null when none). UI thread only.</summary>
        internal PendingCopy Pending { get; set; }

        public HistoryTab(WindowHistory owner, int number, string queryText, int run, int resultNumber, int resultsInRun, DateTime runTime, string[] columns, string[] columnTypes, long totalRows)
        {
            Owner = owner; Number = number; QueryText = queryText; Run = run; ResultNumber = resultNumber; ResultsInRun = resultsInRun;
            RunTime = runTime; QueryHint = MakeHint(queryText); Columns = columns; TotalRows = totalRows;
            ColumnTypes = columnTypes != null && columnTypes.Length == columns.Length ? columnTypes : new string[columns.Length];
            Kinds = ColumnTypes.Select(ColumnKinds.FromServerType).ToArray();
            EstimatedBytes = RowBytes(columns);
        }

        /// <summary>Approximate memory of one row (UTF-16 chars + per-cell overhead).</summary>
        public static long RowBytes(string[] r)
        {
            long b = 0;
            foreach (var c in r) b += (long)(c?.Length ?? 0) * 2 + Limits.PerCellOverheadBytes;
            return b;
        }

        public bool Truncated => TotalRows > Limits.MaxRowsPerResultSet || MemoryLimited;

        public string Label => IsPlanOnly ? $"Plan {Number}" : $"Result {Number}";

        /// <summary>Shown above the grid: which run, when, how many rows, and the start of the query.</summary>
        public string Details => IsPlanOnly
            ? $"Run {Run} · {RunTime:HH:mm:ss} · {Plan?.Kind ?? ""} execution plan, no result sets · {QueryHint}"
            : $"Run {Run} · result {ResultNumber} of {ResultsInRun} · {RunTime:HH:mm:ss} · {Note} · {QueryHint}";

        /// <summary>
        /// Header line plus rows. Tab and pipe are joined as-is (like SSMS's "Copy with Headers");
        /// comma is CSV (RFC 4180): values containing a comma, quote or line break are quoted, quotes doubled.
        /// </summary>
        public string ToDelimitedText(char delimiter)
        {
            Func<string, string> cell = delimiter == ',' ? (Func<string, string>)CsvQuote : (v => v ?? "");
            var sb = new System.Text.StringBuilder();
            sb.Append(string.Join(delimiter.ToString(), Columns.Select(cell))).Append("\r\n");
            foreach (var r in Rows) sb.Append(string.Join(delimiter.ToString(), r.Select(cell))).Append("\r\n");
            return sb.ToString();
        }

        /// <summary>
        /// The first Limits.HtmlMaxRows rows as an HTML table with inline styles (email clients drop style sheets).
        /// Numbers are right-aligned; line breaks become &lt;br&gt;. Caption when rows were left out.
        /// </summary>
        public string ToHtmlTable(out int rowsIncluded)
        {
            const string cellStyle = "border:1px solid #a0a0a0;padding:2px 6px;vertical-align:top;";
            var enc = new Func<string, string>(v =>
            {
                v = v ?? "";
                if (v.Length > Limits.HtmlMaxCellChars) v = v.Substring(0, Limits.HtmlMaxCellChars) + "…";
                return System.Net.WebUtility.HtmlEncode(v).Replace("\r\n", "<br>").Replace("\n", "<br>").Replace("\r", "<br>");
            });
            rowsIncluded = Math.Min(Rows.Count, Limits.HtmlMaxRows);
            long total = Math.Max(TotalRows, Rows.Count);
            var sb = new System.Text.StringBuilder();
            sb.Append("<table style=\"border-collapse:collapse;font-family:'Segoe UI',Arial,sans-serif;font-size:10pt;\">").Append("\r\n");
            if (total > rowsIncluded)
                sb.Append("<caption style=\"text-align:left;font-weight:bold;padding:2px 0;\">")
                  .Append(enc($"{Label}: first {rowsIncluded:N0} of {total:N0} rows")).Append("</caption>\r\n");
            sb.Append("<tr>");
            foreach (var c in Columns)
                sb.Append("<th style=\"").Append(cellStyle).Append("background:#e8e8e8;text-align:left;\">")
                  .Append(enc(string.IsNullOrEmpty(c) ? "(No column name)" : c)).Append("</th>");
            sb.Append("</tr>\r\n");
            for (int r = 0; r < rowsIncluded; r++)
            {
                sb.Append("<tr>");
                var row = Rows[r];
                for (int c = 0; c < row.Length; c++)
                    sb.Append("<td style=\"").Append(cellStyle).Append(Kinds[c] == ColumnKind.Number ? "text-align:right;" : "").Append("\">")
                      .Append(enc(row[c])).Append("</td>");
                sb.Append("</tr>\r\n");
            }
            sb.Append("</table>");
            return sb.ToString();
        }

        private static string CsvQuote(string v)
        {
            if (v == null) return "";
            return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }

        /// <summary>The executed text; marked when the run produced several result sets.</summary>
        public string QueryForClipboard => (ResultsInRun > 1 && !IsPlanOnly ? "--Batch SQL Run--\r\n" : "") + (QueryText ?? "");

        public void AddRows(IEnumerable<string[]> rows)
        {
            foreach (var r in rows)
            {
                Rows.Add(r);
                EstimatedBytes += RowBytes(r);
            }
            Version++;
        }

        public string Note
        {
            get
            {
                var shown = Rows.Count;
                switch (State)
                {
                    case CopyState.Loading: return $"Copying rows… {shown:N0} of {Math.Min(TotalRows, Limits.MaxRowsPerResultSet):N0} so far.";
                    case CopyState.Stopped: return $"Partial copy: {shown:N0} of {TotalRows:N0} rows. {StateDetail}";
                    case CopyState.Failed: return $"Partial copy: {shown:N0} of {TotalRows:N0} rows. The copy failed and was stopped.";
                }
                if (MemoryLimited) return $"TRUNCATED: first {shown:N0} of {TotalRows:N0} rows kept (memory limit {Limits.MaxBytesPerResultSet / (1024 * 1024):N0} MB per result)";
                return Truncated ? $"TRUNCATED: first {shown:N0} of {TotalRows:N0} rows kept (limit {Limits.MaxRowsPerResultSet:N0})"
                                 : $"{shown:N0} row{(shown == 1 ? "" : "s")}";
            }
        }

        public static string MakeHint(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return "(query)";
            var lines = query.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal));
            var s = Regex.Replace(string.Join(" ", lines), @"\s+", " ").Trim();
            if (s.Length == 0) s = "(query)";
            return s.Length <= Limits.QueryHintChars ? s : s.Substring(0, Limits.QueryHintChars) + "…";
        }
    }

    /// <summary>History for one query window (keyed on its SqlScriptEditorControl instance).</summary>
    internal sealed class WindowHistory
    {
        private static int _nextId;

        public int Id { get; } = System.Threading.Interlocked.Increment(ref _nextId);
        public object Editor { get; }
        public object ResultsControl { get; set; }
        public Delegate CompletedHandler { get; set; }
        public EventHandler DisposedHandler { get; set; }
        public bool HistoryOn { get; set; }
        public int RunCounter { get; set; }
        public int TabCounter { get; set; }
        public string Caption { get; set; }
        public string Status { get; set; }
        public List<HistoryTab> Tabs { get; } = new List<HistoryTab>();

        public WindowHistory(object editor) { Editor = editor; }
    }

    /// <summary>All windows' histories; enforces limits. UI thread only.</summary>
    internal sealed class HistoryStore
    {
        private readonly Dictionary<object, WindowHistory> _windows = new Dictionary<object, WindowHistory>(ReferenceEqualityComparer.Instance);

        /// <summary>Raised (UI thread) when a window's tabs or status change. Argument may be null for "everything".</summary>
        public event Action<WindowHistory> Changed;

        /// <summary>Called for a tab that is being dropped while a background copy is running for it.</summary>
        public Action<HistoryTab> CancelPending { get; set; }

        public IEnumerable<WindowHistory> Windows => _windows.Values;

        public WindowHistory Find(object editor) => editor != null && _windows.TryGetValue(editor, out var w) ? w : null;

        public WindowHistory GetOrAdd(object editor)
        {
            if (!_windows.TryGetValue(editor, out var w)) { w = new WindowHistory(editor); _windows.Add(editor, w); }
            return w;
        }

        public void Remove(WindowHistory w)
        {
            if (w == null) return;
            foreach (var t in w.Tabs) if (t.Pending != null) CancelPending?.Invoke(t);
            w.Tabs.Clear();
            _windows.Remove(w.Editor);
            Raise(w);
        }

        public void AddTab(HistoryTab tab)
        {
            tab.Owner.Tabs.Add(tab);
            Enforce();
            Raise(tab.Owner);
        }

        public void CloseTab(HistoryTab tab)
        {
            if (tab.Pending != null) CancelPending?.Invoke(tab);
            tab.Owner.Tabs.Remove(tab);
            Raise(tab.Owner);
        }

        public void CloseAll(WindowHistory w)
        {
            if (w == null) return;
            foreach (var t in w.Tabs.ToList()) if (t.Pending != null) CancelPending?.Invoke(t);
            w.Tabs.Clear();
            Raise(w);
        }

        public void ClearEverything()
        {
            foreach (var w in _windows.Values.ToList()) Remove(w);
            Raise(null);
        }

        public long TotalBytes => _windows.Values.SelectMany(w => w.Tabs).Sum(t => t.EstimatedBytes);

        /// <summary>Per-window tab cap, then the global memory ceiling. Oldest tabs go first.</summary>
        public void Enforce()
        {
            foreach (var w in _windows.Values)
                while (w.Tabs.Count > Limits.MaxTabsPerWindow) Drop(w.Tabs[0]);

            var total = TotalBytes;
            while (total > Limits.MaxTotalBytes)
            {
                var oldest = _windows.Values.SelectMany(w => w.Tabs).OrderBy(t => t.Seq).FirstOrDefault();
                if (oldest == null) break;
                total -= oldest.EstimatedBytes;
                Drop(oldest);
            }
        }

        private void Drop(HistoryTab t)
        {
            if (t.Pending != null) CancelPending?.Invoke(t);
            t.Owner.Tabs.Remove(t);
            Raise(t.Owner);
        }

        public void Raise(WindowHistory w)
        {
            try { Changed?.Invoke(w); } catch (Exception ex) { Log.Error("HistoryStore.Changed", ex); }
        }
    }

    internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }
}
