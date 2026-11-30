using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ResultsHistory
{
    internal enum CopyState { Complete, Loading, Stopped, Failed }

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
        public long TotalRows { get; }
        public List<string[]> Rows { get; } = new List<string[]>();
        public CopyState State { get; set; } = CopyState.Complete;
        public string StateDetail { get; set; }
        public long EstimatedBytes { get; private set; }
        public int Version { get; private set; }

        /// <summary>Background copy still running for this tab (null when none). UI thread only.</summary>
        internal PendingCopy Pending { get; set; }

        public HistoryTab(WindowHistory owner, int number, string queryText, int run, int resultNumber, int resultsInRun, DateTime runTime, string[] columns, long totalRows)
        {
            Owner = owner; Number = number; QueryText = queryText; Run = run; ResultNumber = resultNumber; ResultsInRun = resultsInRun;
            RunTime = runTime; QueryHint = MakeHint(queryText); Columns = columns; TotalRows = totalRows;
            EstimatedBytes = columns.Sum(c => (long)(c?.Length ?? 0) * 2 + Limits.PerCellOverheadBytes);
        }

        public bool Truncated => TotalRows > Limits.MaxRowsPerResultSet;

        public string Label => $"Result {Number}";

        /// <summary>Shown above the grid: which run, when, how many rows, and the start of the query.</summary>
        public string Details =>
            $"Run {Run} · result {ResultNumber} of {ResultsInRun} · {RunTime:HH:mm:ss} · {Note} · {QueryHint}";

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

        private static string CsvQuote(string v)
        {
            if (v == null) return "";
            return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }

        /// <summary>The executed text; marked when the run produced several result sets.</summary>
        public string QueryForClipboard => (ResultsInRun > 1 ? "--Batch SQL Run--\r\n" : "") + (QueryText ?? "");

        public void AddRows(IEnumerable<string[]> rows)
        {
            foreach (var r in rows)
            {
                Rows.Add(r);
                long b = 0;
                foreach (var c in r) b += (long)(c?.Length ?? 0) * 2 + Limits.PerCellOverheadBytes;
                EstimatedBytes += b;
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
