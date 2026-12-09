using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>A background copy of the rows that did not fit in the UI-thread time budget.</summary>
    internal sealed class PendingCopy
    {
        public HistoryTab Tab;
        public readonly CancellationTokenSource Cts = new CancellationTokenSource();
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public string StopReason;
        public volatile bool MemoryLimited;
    }

    /// <summary>
    /// Hooks SSMS's "execution completed" event per query window and copies result sets into the history.
    /// Copy strategy (Phase 0 option 3):
    ///  1. On completion (UI thread) copy rows through our OWN storage view for up to Limits.SyncCopyBudgetMs.
    ///  2. Copy the rest on a background thread.
    ///  3. Before any SQL Editor command (Execute, Results To, ...) or a document closing, stop background copies and
    ///     close our view, so SSMS can delete its temp file (holding it open causes an SSMS error dialog).
    /// </summary>
    internal sealed class CaptureService
    {
        private readonly ResultsHistoryPackage _pkg;
        private readonly HistoryStore _store;
        private readonly List<PendingCopy> _pending = new List<PendingCopy>();
        private SsmsInternals _internals;
        private bool _internalsFailed;
        private int _consecutiveFailures;

        // Test hooks (only reachable when SSMS runs with RESULTSHISTORY_TESTHOOKS=1).
        public int TestFailRemaining;
        public bool TestSlowCopy;

        public CaptureService(ResultsHistoryPackage pkg, HistoryStore store)
        {
            _pkg = pkg; _store = store;
            _store.CancelPending = tab => { if (tab.Pending != null) Cancel(tab.Pending, "Stopped because the tab was closed."); };
        }

        public bool InternalsFailed => _internalsFailed;
        public bool HasPending => _pending.Count > 0;
        public int PendingCount => _pending.Count;

        /// <summary>Resolve SSMS internals from the first query window seen. False = go inert.</summary>
        public bool EnsureInternals(object editor)
        {
            if (_internals != null) return true;
            if (_internalsFailed || editor == null) return false;
            var t = editor.GetType();
            while (t != null && t.FullName != SsmsInternals.EditorTypeName) t = t.BaseType;
            _internals = t == null ? null : SsmsInternals.TryCreate(t, out var err);
            if (_internals == null)
            {
                _internalsFailed = true;
                Log.Info("SSMS internals not found; Results History is inactive for this session.");
                _pkg.Notify("internals", "Results History could not find the SSMS internals it needs (SSMS may have been updated). It is turned off for this session; SSMS is not affected.");
                return false;
            }
            Log.Info("SSMS internals resolved.");
            return true;
        }

        // ------------------------------------------------------------------ hooks

        private sealed class CompletedSink
        {
            private readonly CaptureService _svc; private readonly WindowHistory _w;
            public CompletedSink(CaptureService svc, WindowHistory w) { _svc = svc; _w = w; }
            public void OnCompleted(object sender, EventArgs e) => _svc.OnCompleted(_w, sender, e);
        }

        public bool Hook(WindowHistory w)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!EnsureInternals(w.Editor)) return false;
            if (w.CompletedHandler != null) return true;
            w.ResultsControl = _internals.GetResultsControl(w.Editor);
            var sink = new CompletedSink(this, w);
            w.CompletedHandler = Delegate.CreateDelegate(_internals.CompletedHandlerType, sink, typeof(CompletedSink).GetMethod(nameof(CompletedSink.OnCompleted)));
            _internals.AddCompleted(w.ResultsControl, w.CompletedHandler);
            if (w.DisposedHandler == null && w.Editor is IComponent comp)
            {
                w.DisposedHandler = (s, e) => OnEditorDisposed(w);
                comp.Disposed += w.DisposedHandler;
            }
            Log.Info($"window {w.Id}: hooked");
            return true;
        }

        public void Unhook(WindowHistory w)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (w.CompletedHandler != null && w.ResultsControl != null) _internals?.RemoveCompleted(w.ResultsControl, w.CompletedHandler);
            }
            catch (Exception ex) { Log.Error("Unhook", ex); }
            w.CompletedHandler = null;
            Log.Info($"window {w.Id}: unhooked");
        }

        public void UnhookAll(string reason)
        {
            CancelAll(reason);
            foreach (var w in _store.Windows.ToList())
            {
                Unhook(w);
                try { if (w.DisposedHandler != null && w.Editor is IComponent c) c.Disposed -= w.DisposedHandler; } catch { }
                w.DisposedHandler = null;
            }
        }

        private void OnEditorDisposed(WindowHistory w)
        {
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Log.Info($"window {w.Id}: closed, discarding {w.Tabs.Count} tab(s)");
                Unhook(w);
                _store.Remove(w);
                _pkg.OnWindowClosed(w);
            }
            catch (Exception ex) { Log.Error("OnEditorDisposed", ex); }
        }

        // ------------------------------------------------------------------ capture

        private void OnCompleted(WindowHistory w, object sender, EventArgs e)
        {
            try
            {
                if (!_pkg.IsActive || !w.HistoryOn || w.CompletedHandler == null) return;
                ThreadHelper.ThrowIfNotOnUIThread();
                if (TestFailRemaining > 0) { TestFailRemaining--; throw new InvalidOperationException("test hook: simulated capture failure"); }
                Capture(w, sender, e);
                _consecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                _consecutiveFailures++;
                Log.Error($"capture failed ({_consecutiveFailures} in a row)", ex);
                if (_consecutiveFailures >= Limits.MaxConsecutiveFailures)
                    _pkg.SelfDisable($"Results History turned itself off after {_consecutiveFailures} capture failures in a row. SSMS is not affected. Restart SSMS to try again.");
            }
        }

        /// <summary>
        /// The plan SSMS shows for this run, or null. SSMS fills its Execution Plan tab before ScriptExecutionCompleted
        /// and removes it when a run has no plan, so this is always the plan of the run that just finished.
        /// </summary>
        private RunPlan TakePlan(WindowHistory w)
        {
            string xml;
            try { xml = PlanSource.TryGetPlanXml(w.Editor, out _); }
            catch (Exception ex) { Log.Error("reading the execution plan", ex); return null; }
            if (xml == null) return null;
            if ((long)xml.Length * 2 > Limits.MaxPlanBytes)
            {
                Log.Info($"window {w.Id}: execution plan of {xml.Length:N0} characters is over the limit; not kept");
                return null;
            }
            return new RunPlan(xml);
        }

        /// <summary>A run with a plan but nothing for the grid (estimated plan, UPDATE with the actual plan, Results to Text).</summary>
        private void AddPlanOnlyTab(WindowHistory w, object sqlExec, RunPlan plan)
        {
            var run = ++w.RunCounter;
            var tab = new HistoryTab(w, ++w.TabCounter, SafeText(sqlExec), run, 1, 0, DateTime.Now, new string[0], new string[0], 0);
            tab.AttachPlan(plan, countMemory: true);
            _store.AddTab(tab);
            _pkg.ShowToolWindow(activate: false);
            Log.Info($"window {w.Id}: run {run} kept its {plan.Kind} execution plan (no result sets)");
        }

        private void Capture(WindowHistory w, object sqlExec, EventArgs e)
        {
            var plan = TakePlan(w);
            var mode = _internals.GetExecutionMode(w.ResultsControl);
            if (mode != "ResultsToGrid")
            {
                w.Status = $"The last run used {mode}. Results History only captures Results to Grid" + (plan != null ? "; its execution plan was kept." : ".");
                if (plan != null) AddPlanOnlyTab(w, sqlExec, plan);
                _store.Raise(w);
                return;
            }
            var containers = _internals.GetContainers(w.ResultsControl);
            if (containers == null || containers.Count == 0)
            {
                if (plan != null) { w.Status = null; AddPlanOnlyTab(w, sqlExec, plan); }
                else w.Status = $"The last run ({_internals.GetExecutionResult(e)}) returned no result sets.";
                _store.Raise(w);
                return;
            }

            var run = ++w.RunCounter;
            var now = DateTime.Now;
            var queryText = SafeText(sqlExec);
            var n = containers.Count;
            var sw = Stopwatch.StartNew();
            var budget = TestSlowCopy ? 0 : Limits.SyncCopyBudgetMs;

            for (int i = 0; i < n; i++)
            {
                var rs = _internals.GetResultSet(containers[i]);
                var cols = _internals.GetColumnNames(rs);
                var total = _internals.GetTotalRows(rs);
                var dc = Math.Min(cols.Length, _internals.GetDataColumnCount(rs));
                var tab = new HistoryTab(w, ++w.TabCounter, queryText, run, i + 1, n, now, cols, _internals.GetColumnTypes(rs, cols.Length), total);
                tab.AttachPlan(plan, countMemory: i == 0);
                long want = Math.Min(total, Limits.MaxRowsPerResultSet);

                if (want > 0)
                {
                    var view = _internals.OpenOwnView(rs) ?? throw new InvalidOperationException("result storage not available");
                    var rows = new List<string[]>();
                    long r = 0, bytes = tab.EstimatedBytes;
                    bool full = false;
                    try
                    {
                        while (r < want && sw.ElapsedMilliseconds < budget)
                        {
                            var row = ReadRow(view, r++, dc);
                            bytes += HistoryTab.RowBytes(row);
                            if (bytes > Limits.MaxBytesPerResultSet) { full = true; break; }
                            rows.Add(row);
                        }
                    }
                    catch { DisposeView(view); throw; }
                    tab.AddRows(rows);
                    if (full) { tab.MemoryLimited = true; DisposeView(view); }
                    else if (r < want) StartBackground(tab, view, r, want, dc, bytes);
                    else DisposeView(view);
                }
                _store.AddTab(tab);
            }
            w.Status = null;
            // History is on for this window, so bring the Results History window back if the user closed it
            // (shown without taking focus from the query window).
            _pkg.ShowToolWindow(activate: false);
            Log.Info($"window {w.Id}: run {run} captured {n} result set(s){(plan != null ? " and its " + plan.Kind + " plan" : "")}, {sw.ElapsedMilliseconds}ms on UI thread, {_pending.Count} background copy(ies)");
            _store.Raise(w);
        }

        private string SafeText(object sqlExec)
        {
            try { return _internals.GetExecutedText(sqlExec); } catch { return null; }
        }

        private string[] ReadRow(object view, long row, int cols)
        {
            var a = new string[cols];
            for (int c = 0; c < cols; c++) a[c] = _internals.ReadCell(view, row, c);
            return a;
        }

        private static void DisposeView(object view)
        {
            try { (view as IDisposable)?.Dispose(); } catch (Exception ex) { Log.Error("dispose view", ex); }
        }

        // ------------------------------------------------------------------ background copy

        private void StartBackground(HistoryTab tab, object view, long from, long to, int cols, long bytesSoFar)
        {
            var p = new PendingCopy { Tab = tab };
            tab.Pending = p;
            tab.State = CopyState.Loading;
            _pending.Add(p);
            var slow = TestSlowCopy;

            Task.Run(() =>
            {
                var rows = new List<string[]>();
                Exception error = null;
                try
                {
                    for (long r = from; r < to; r++)
                    {
                        if (p.Cts.IsCancellationRequested) break;
                        if (slow && r % 5 == 0) Thread.Sleep(1);
                        var row = ReadRow(view, r, cols);
                        bytesSoFar += HistoryTab.RowBytes(row);
                        if (bytesSoFar > Limits.MaxBytesPerResultSet) { p.MemoryLimited = true; break; }
                        rows.Add(row);
                    }
                }
                catch (Exception ex) { error = ex; }
                finally
                {
                    DisposeView(view);   // release SSMS's temp file BEFORE signalling
                    p.Done.Set();
                }
                _ = _pkg.JoinableTaskFactory.RunAsync(async () =>
                {
                    await _pkg.JoinableTaskFactory.SwitchToMainThreadAsync();
                    FinishBackground(p, rows, error);
                });
            });
        }

        private void FinishBackground(PendingCopy p, List<string[]> rows, Exception error)
        {
            try
            {
                _pending.Remove(p);
                var tab = p.Tab;
                tab.Pending = null;
                tab.AddRows(rows);
                tab.MemoryLimited |= p.MemoryLimited;
                if (error != null) { tab.State = CopyState.Failed; Log.Error("background copy", error); }
                else if (p.Cts.IsCancellationRequested) { tab.State = CopyState.Stopped; tab.StateDetail = p.StopReason; }
                else tab.State = CopyState.Complete;
                _store.Enforce();
                _store.Raise(tab.Owner);
            }
            catch (Exception ex) { Log.Error("FinishBackground", ex); }
        }

        /// <summary>UI thread. Stop one background copy and wait until it has closed SSMS's temp file.</summary>
        private void Cancel(PendingCopy p, string reason)
        {
            if (p.Done.IsSet) return;
            p.StopReason = reason;
            p.Cts.Cancel();
            var sw = Stopwatch.StartNew();
            if (!p.Done.Wait(Limits.CancelWaitMs)) Log.Info($"background copy did not stop within {Limits.CancelWaitMs}ms");
            else Log.Info($"background copy stopped in {sw.ElapsedMilliseconds}ms ({reason})");
        }

        /// <summary>UI thread. Called before SSMS can dispose result storage.</summary>
        public void CancelAll(string reason)
        {
            foreach (var p in _pending.ToList()) Cancel(p, reason);
        }

        /// <summary>UI thread. Stop the background copies belonging to one query window.</summary>
        public void CancelFor(object editor, string reason)
        {
            foreach (var p in _pending.Where(x => ReferenceEquals(x.Tab.Owner.Editor, editor)).ToList()) Cancel(p, reason);
        }
    }
}
