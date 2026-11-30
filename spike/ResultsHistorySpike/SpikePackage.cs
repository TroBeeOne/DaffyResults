using System;
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ResultsHistorySpike
{
    /// <summary>
    /// Phase 0 discovery package. Everything it learns goes to the "Results History Spike" Output pane.
    /// Nothing is written to disk. Every entry point catches all exceptions.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class SpikePackage : AsyncPackage, IVsSelectionEvents, IVsRunningDocTableEvents3
    {
        public const string PackageGuidString = "3c1f5c2e-8a4b-4d7e-9b2a-6e0f1d2c3b4a";
        private static readonly Guid CmdSet = new Guid("a6b8e2d4-1c3f-4e5a-8b7d-9f0e1a2b3c4d");
        private static readonly Guid PaneGuid = new Guid("5e0b9d7a-2c41-4f63-b1a8-0d3e7c9f2a6b");
        private const string SqlEditorType = "Microsoft.SqlServer.Management.UI.VSIntegration.Editors.SqlScriptEditorControl";

        private IVsOutputWindowPane _pane;
        private IVsMonitorSelection _monSel;
        private IVsRunningDocumentTable _rdt;
        private uint _selCookie, _rdtCookie;
        private int _windowCounter;
        private readonly ConditionalWeakTable<object, WindowState> _states = new ConditionalWeakTable<object, WindowState>();
        private WeakReference _lastEditor = new WeakReference(null);

        internal bool ArmFailure;
        internal volatile bool SlowCopy;
        internal int ConsecutiveFailures;
        internal bool SelfDisabled;

        protected override async Task InitializeAsync(CancellationToken ct, IProgress<ServiceProgressData> progress)
        {
            // Phase 0 Q2: deliberate load failure, to see how SSMS reacts.
            if (Environment.GetEnvironmentVariable("RHSPIKE_THROW_ON_LOAD") == "1")
                throw new InvalidOperationException("RHSPIKE_THROW_ON_LOAD=1: deliberate failure in InitializeAsync");

            await JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            try
            {
                var ow = (IVsOutputWindow)await GetServiceAsync(typeof(SVsOutputWindow));
                var g = PaneGuid;
                ow.CreatePane(ref g, "Results History Spike", 1, 0);
                ow.GetPane(ref g, out _pane);

                var sqlEditorsAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SQLEditors");
                Log($"LOADED pid={Process.GetCurrentProcess().Id} exe={Process.GetCurrentProcess().MainModule.FileName}");
                Log($"  CLR={Environment.Version} 64bit={Environment.Is64BitProcess} SQLEditors loaded at init={(sqlEditorsAsm != null ? sqlEditorsAsm.GetName().Version.ToString() : "no")}");

                var mcs = (OleMenuCommandService)await GetServiceAsync(typeof(IMenuCommandService));
                var toggle = new OleMenuCommand(Safe(OnToggleHistory), new CommandID(CmdSet, 0x0100));
                toggle.BeforeQueryStatus += SafeEvt(OnToggleQueryStatus);
                mcs.AddCommand(toggle);
                mcs.AddCommand(new OleMenuCommand(Safe(OnProbe), new CommandID(CmdSet, 0x0101)));
                mcs.AddCommand(new OleMenuCommand(Safe(OnToggleResultsPane), new CommandID(CmdSet, 0x0102)));
                mcs.AddCommand(new OleMenuCommand(Safe((s, e) => { ArmFailure = true; Log("ARMED: next 3 captures will throw"); }), new CommandID(CmdSet, 0x0103)));
                mcs.AddCommand(new OleMenuCommand(Safe((s, e) => { SlowCopy = true; Log("ARMED: next background copy sleeps 1ms per row"); }), new CommandID(CmdSet, 0x0104)));

                _monSel = (IVsMonitorSelection)await GetServiceAsync(typeof(SVsShellMonitorSelection));
                _monSel.AdviseSelectionEvents(this, out _selCookie);
                _rdt = (IVsRunningDocumentTable)await GetServiceAsync(typeof(SVsRunningDocumentTable));
                _rdt.AdviseRunningDocTableEvents(this, out _rdtCookie);

                if (_monSel.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var cur) == 0 && cur is IVsWindowFrame f)
                    OnFrameActivated(f);
                Log("INIT complete");
            }
            catch (Exception ex) { Log("INIT FAILED: " + ex); }
        }

        // ---------------------------------------------------------------- logging / safety

        internal void Log(string msg)
        {
            try
            {
                var line = $"[{DateTime.Now:HH:mm:ss.fff} t{Thread.CurrentThread.ManagedThreadId}{(ThreadHelper.CheckAccess() ? "/UI" : "")}] {msg}\r\n";
                if (_pane != null) _pane.OutputStringThreadSafe(line); else Debug.Write(line);
            }
            catch { /* never throw from logging */ }
        }

        private EventHandler Safe(EventHandler h) => (s, e) => { try { h(s, e); } catch (Exception ex) { Log("COMMAND EXCEPTION: " + ex); } };
        private EventHandler SafeEvt(EventHandler h) => Safe(h);

        // ---------------------------------------------------------------- query window identity

        private object GetSqlEditor(IVsWindowFrame frame, out string detail)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            detail = "";
            if (frame == null) return null;
            frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var docView);
            detail = R.TypeChain(docView);
            return R.IsOrDerivesFrom(docView, SqlEditorType) ? docView : null;
        }

        private static string FrameInfo(IVsWindowFrame f)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            f.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var cap);
            f.GetProperty((int)__VSFPROPID.VSFPROPID_pszMkDocument, out var mk);
            f.GetProperty((int)__VSFPROPID.VSFPROPID_DocCookie, out var cookie);
            return $"caption='{cap}' moniker='{mk}' docCookie={cookie}";
        }

        private WindowState StateFor(object editor)
        {
            if (_states.TryGetValue(editor, out var st)) return st;
            st = new WindowState(this, editor, "W" + Interlocked.Increment(ref _windowCounter));
            _states.Add(editor, st);
            st.Hook();
            return st;
        }

        private void OnFrameActivated(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var editor = GetSqlEditor(frame, out var detail);
            if (editor == null)
            {
                Log($"ACTIVATE non-query document ({detail}); keeping last query window. {FrameInfo(frame)}");
                return;
            }
            var st = StateFor(editor);
            _lastEditor = new WeakReference(editor);
            Log($"ACTIVATE query window id={st.Id} history={(st.HistoryOn ? "ON" : "off")} editorHash={RuntimeHelpers.GetHashCode(editor)} {FrameInfo(frame)}");
        }

        internal object ActiveEditor()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_monSel != null && _monSel.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var cur) == 0 && cur is IVsWindowFrame f)
            {
                var ed = GetSqlEditor(f, out _);
                if (ed != null) return ed;
            }
            return _lastEditor.Target;
        }

        // IVsSelectionEvents
        public int OnElementValueChanged(uint elementid, object varValueOld, object varValueNew)
        {
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (elementid == (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame && varValueNew is IVsWindowFrame f)
                    OnFrameActivated(f);
                else if (elementid == (uint)VSConstants.VSSELELEMID.SEID_WindowFrame && varValueNew is IVsWindowFrame wf)
                {
                    wf.GetProperty((int)__VSFPROPID.VSFPROPID_Type, out var type);
                    wf.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var cap);
                    if (Equals(type, (int)__WindowFrameTypeFlags.WINDOWFRAMETYPE_Tool))
                        Log($"FOCUS tool window '{cap}' (active document frame unchanged)");
                }
            }
            catch (Exception ex) { Log("SELECTION EXCEPTION: " + ex); }
            return VSConstants.S_OK;
        }
        public int OnSelectionChanged(IVsHierarchy a, uint b, IVsMultiItemSelect c, ISelectionContainer d, IVsHierarchy e, uint f, IVsMultiItemSelect g, ISelectionContainer h) => VSConstants.S_OK;
        public int OnCmdUIContextChanged(uint dwCmdUICookie, int fActive) => VSConstants.S_OK;

        // IVsRunningDocTableEvents3 (rename / save / close evidence)
        public int OnAfterAttributeChangeEx(uint docCookie, uint grfAttribs, IVsHierarchy hOld, uint idOld, string mkOld, IVsHierarchy hNew, uint idNew, string mkNew)
        {
            try { if ((grfAttribs & (uint)__VSRDTATTRIB.RDTA_MkDocument) != 0) Log($"RDT rename docCookie={docCookie} '{mkOld}' -> '{mkNew}'"); }
            catch (Exception ex) { Log("RDT EXCEPTION: " + ex); }
            return VSConstants.S_OK;
        }
        public int OnBeforeLastDocumentUnlock(uint docCookie, uint lockType, uint readLocks, uint editLocks)
        {
            try { if (readLocks + editLocks <= 1) Log($"RDT last unlock (closing) docCookie={docCookie} read={readLocks} edit={editLocks}"); }
            catch { }
            return VSConstants.S_OK;
        }
        public int OnAfterSave(uint docCookie) { Log($"RDT saved docCookie={docCookie}"); return VSConstants.S_OK; }
        public int OnBeforeSave(uint docCookie) => VSConstants.S_OK;
        public int OnAfterFirstDocumentLock(uint docCookie, uint lockType, uint readLocks, uint editLocks) => VSConstants.S_OK;
        public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;
        public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame) => VSConstants.S_OK;
        public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;

        // ---------------------------------------------------------------- commands

        private void OnToggleQueryStatus(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var cmd = (OleMenuCommand)sender;
            var ed = ActiveEditor();
            cmd.Visible = true;
            cmd.Enabled = ed != null && !SelfDisabled;
            cmd.Checked = ed != null && StateFor(ed).HistoryOn;
        }

        private void OnToggleHistory(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var ed = ActiveEditor();
            if (ed == null) { Log("TOGGLE: no query window"); return; }
            var st = StateFor(ed);
            st.HistoryOn = !st.HistoryOn;
            Log($"TOGGLE window {st.Id} history -> {(st.HistoryOn ? "ON" : "off")}");
        }

        private void OnProbe(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _monSel.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var cur);
            var frame = cur as IVsWindowFrame;
            var ed = GetSqlEditor(frame, out var detail);
            Log($"PROBE docView type chain: {detail}");
            if (frame != null) Log("PROBE frame: " + FrameInfo(frame));
            if (ed == null) { Log("PROBE: active document is not a SQL query window"); return; }
            var st = StateFor(ed);
            var rc = R.Field(ed, "m_sqlResultsControl");
            Log($"PROBE id={st.Id} resultsControl={R.TypeChain(rc)}");
            Log($"PROBE SqlExecutionMode={R.Prop(rc, "SqlExecutionMode")} ResultsControlVisible={R.Prop(ed, "ResultsControlVisible")} IsExecuting={R.Prop(ed, "IsExecuting")}");
            var page = R.Field(rc, "m_gridResultsPage");
            Log($"PROBE gridPage={R.TypeChain(page)} NumberOfGrids={(page == null ? "n/a" : R.Prop(page, "NumberOfGrids"))}");
        }

        private void OnToggleResultsPane(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var ed = ActiveEditor();
            if (ed == null) { Log("PANE: no query window"); return; }
            var before = (bool)R.Prop(ed, "ResultsControlVisible");
            R.Call(ed, "ToggleResultsControl", !before);
            Log($"PANE window {StateFor(ed).Id}: ResultsControlVisible {before} -> {R.Prop(ed, "ResultsControlVisible")}");
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (_selCookie != 0) _monSel?.UnadviseSelectionEvents(_selCookie);
                    if (_rdtCookie != 0) _rdt?.UnadviseRunningDocTableEvents(_rdtCookie);
                }
            }
            catch { }
            base.Dispose(disposing);
        }
    }

    /// <summary>Per query window state. Keyed on the SqlScriptEditorControl instance (lives exactly as long as the window).</summary>
    internal sealed class WindowState
    {
        private readonly SpikePackage _pkg;
        private readonly WeakReference _editor;
        private object _resultsControl;
        private Delegate _completedHandler;
        private DateTime _startedAt;
        private int _runs;

        public string Id { get; }
        public bool HistoryOn { get; set; }

        public WindowState(SpikePackage pkg, object editor, string id) { _pkg = pkg; _editor = new WeakReference(editor); Id = id; }

        public void Hook()
        {
            try
            {
                var editor = _editor.Target;
                ((IComponent)editor).Disposed += (s, e) => _pkg.Log($"CLOSED query window {Id} (SqlScriptEditorControl.Disposed) - history would be discarded here");

                _resultsControl = R.Field(editor, "m_sqlResultsControl");
                var completed = R.Event(_resultsControl, "ScriptExecutionCompleted");
                _completedHandler = Delegate.CreateDelegate(completed.EventHandlerType, this, typeof(WindowState).GetMethod(nameof(OnCompleted)));
                completed.GetAddMethod(true).Invoke(_resultsControl, new object[] { _completedHandler });

                var started = R.Event(_resultsControl, "ScriptExecutionStarted");
                started.GetAddMethod(true).Invoke(_resultsControl, new object[] { new EventHandler(OnStarted) });
                _pkg.Log($"HOOKED window {Id}: ScriptExecutionCompleted ({completed.EventHandlerType.Name}) + ScriptExecutionStarted");
            }
            catch (Exception ex) { _pkg.Log($"HOOK FAILED window {Id}: {ex.GetType().Name}: {ex.Message}"); }
        }

        // Phase 0: are the previous run's QEResultSet objects still readable once the next run starts / completes?
        private object _prevRs; private int _prevOffset;

        private string ProbePrev()
        {
            if (_prevRs == null) return "n/a";
            string a, b;
            try { a = "sharedView='" + R.Call(_prevRs, "GetCellDataAsString", 0L, _prevOffset) + "'"; }
            catch (Exception ex) { var r = ex.InnerException ?? ex; a = "sharedView NOT readable: " + r.GetType().Name + ": " + r.Message; }
            try
            {
                // a brand-new view on the old storage, to tell "data gone" from "shared cursor moved"
                var fresh = R.Call(R.Field(_prevRs, "m_storage"), "GetStorageView");
                b = "freshView='" + R.Call(fresh, "GetCellDataAsString", 0L, 0) + "'";
                ((IDisposable)fresh).Dispose();
            }
            catch (Exception ex) { var r = ex.InnerException ?? ex; b = "freshView NOT readable: " + r.GetType().Name + ": " + r.Message; }
            return a + " " + b;
        }

        public void OnStarted(object sender, EventArgs e)
        {
            try { _startedAt = DateTime.Now; _pkg.Log($"EXEC STARTED window {Id} history={(HistoryOn ? "ON" : "off")} prevResultSet={ProbePrev()}"); } catch { }
        }

        public void OnCompleted(object sender, EventArgs e)
        {
            try
            {
                _runs++;
                var result = R.Prop(e, "ExecutionResult");
                _pkg.Log($"EXEC COMPLETED window {Id} run#{_runs} result={result} elapsed={(DateTime.Now - _startedAt).TotalMilliseconds:F0}ms sender={sender?.GetType().Name} history={(HistoryOn ? "ON" : "off")} prevResultSet={ProbePrev()}");
                if (!HistoryOn || _pkg.SelfDisabled) return;

                if (_pkg.ArmFailure) throw new InvalidOperationException("armed test failure in capture");
                Capture(sender);
                _pkg.ConsecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                _pkg.ConsecutiveFailures++;
                var root = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                _pkg.Log($"CAPTURE FAILED ({_pkg.ConsecutiveFailures} in a row) window {Id}: {root}");
                if (_pkg.ConsecutiveFailures >= 3 && !_pkg.SelfDisabled)
                {
                    _pkg.SelfDisabled = true;
                    _pkg.ArmFailure = false;
                    _pkg.Log("SELF-DISABLED after 3 consecutive failures (would show one notice here)");
                }
            }
        }

        private void Capture(object sqlExec)
        {
            var rc = _resultsControl;
            string query;
            try { var span = R.Field(sqlExec, "textSpan"); query = span == null ? "<no span>" : R.Prop(span, "Text") as string; }
            catch (Exception ex) { query = "<textSpan unavailable: " + ex.GetType().Name + ">"; }
            var mode = R.Prop(rc, "SqlExecutionMode");
            var page = R.Field(rc, "m_gridResultsPage");
            var containers = (IList)R.Field(page, "m_gridContainers");
            _pkg.Log($"  mode={mode} grids={containers.Count} NumberOfGrids={R.Prop(page, "NumberOfGrids")} queryText='{Short(query, 70)}'");

            for (int i = 0; i < containers.Count; i++)
            {
                var rs = R.Prop(containers[i], "QEResultSet");
                var cols = (StringCollection)R.Prop(rs, "ColumnNames");
                long rows = (long)R.Prop(rs, "TotalNumberOfRows");
                int dataCols = (int)R.Prop(rs, "NumberOfDataColumns");
                int totalCols = (int)R.Prop(rs, "TotalNumberOfColumns");
                var stored = R.Prop(rs, "StoredAllData");
                var names = string.Join(", ", cols.Cast<string>());
                int offset = totalCols - dataCols; // grid column 0 is the row-number column
                if (i == 0) { _prevRs = rs; _prevOffset = offset; }
                _pkg.Log($"  result #{i + 1}: rows={rows} dataCols={dataCols} totalCols={totalCols} offset={offset} storedAll={stored} cols=[{names}]");
                var first = new StringBuilder();
                if (rows > 0)
                    for (int c = 0; c < dataCols; c++)
                    {
                        var raw = R.Call(rs, "GetCellData", 0L, c + offset);
                        first.Append(c == 0 ? "" : " | ")
                             .Append(Short((string)R.Call(rs, "GetCellDataAsString", 0L, c + offset), 30))
                             .Append(" {").Append(raw?.GetType().Name ?? "null").Append('}');
                    }
                _pkg.Log($"  result #{i + 1}: row1=[{first}]");

                // Timing: copy up to 10,000 rows on a background thread through OUR OWN storage view
                // (independent file reader/cursor; the grid keeps using QEResultSet.m_view).
                var storage = R.Field(rs, "m_storage");
                var ownView = R.Call(storage, "GetStorageView");
                _pkg.Log($"  result #{i + 1}: storage={storage.GetType().Name} file='{R.Call(storage, "GetFileName")}' ownView={ownView.GetType().Name} sameAsGridView={ReferenceEquals(ownView, R.Field(rs, "m_view"))}");
                var idx = i + 1; var cap = (int)Math.Min(rows, 10000); var dc = dataCols;
                var slow = _pkg.SlowCopy; _pkg.SlowCopy = false;
                Task.Run(() =>
                {
                    var sw = Stopwatch.StartNew();
                    long r = 0;
                    try
                    {
                        long chars = 0;
                        for (r = 0; r < cap; r++)
                        {
                            if (slow) Thread.Sleep(1);
                            for (int c = 0; c < dc; c++)
                                chars += ((string)R.Call(ownView, "GetCellDataAsString", r, c))?.Length ?? 0;
                        }
                        var lastRow = (string)R.Call(ownView, "GetCellDataAsString", (long)cap - 1, 0);
                        _pkg.Log($"  result #{idx}: background copy (own view) of {cap} rows x {dc} cols OK in {sw.ElapsedMilliseconds}ms ({chars} chars, last row col1='{lastRow}')");
                    }
                    catch (Exception ex) { var root = ex.InnerException ?? ex; _pkg.Log($"  result #{idx}: background copy FAILED at row {r} after {sw.ElapsedMilliseconds}ms: {root.GetType().Name}: {root.Message}"); }
                    finally { (ownView as IDisposable)?.Dispose(); }
                });
            }
        }

        private static string Short(string s, int n) => s == null ? "<null>" : (s.Length <= n ? s : s.Substring(0, n) + "…").Replace("\r", " ").Replace("\n", " ");
    }
}
