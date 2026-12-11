using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ResultsHistory
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 9)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideToolWindow(typeof(HistoryToolWindow), Style = VsDockStyle.Tabbed, Window = "34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3", Transient = true)]
    [ProvideToolWindow(typeof(PlanViewerToolWindow), Style = VsDockStyle.Float, Width = 1400, Height = 900, Transient = true)]
    [ProvideOptionPage(typeof(OptionsPage), "Results History", "General", 0, 0, true)]
    [ProvideBindingPath]   // so Sylvan.Data.Excel.dll is found in the extension's folder
    public sealed class ResultsHistoryPackage : AsyncPackage, IVsSelectionEvents, IVsRunningDocTableEvents
    {
        public const string PackageGuidString = "8d2f6a1c-5b3e-4f7a-9c10-2e4d6b8a0f13";
        private static readonly Guid CmdSet = new Guid("c3e5a7b9-2d4f-4a6c-8e1b-3f5d7c9e1a24");
        private const string SqlEditorCmdSet = "{52692960-56BC-4989-B5D3-94C47A513E8D}";

        internal static ResultsHistoryPackage Instance { get; private set; }

        internal HistoryStore Store { get; private set; }
        internal CaptureService Capture { get; private set; }
        internal bool Enabled => _options?.Enabled ?? false;
        internal bool SelfDisabled { get; private set; }
        internal bool IsActive => Enabled && !SelfDisabled && Capture != null && !Capture.InternalsFailed;

        /// <summary>The query window whose history is shown (last active query window).</summary>
        internal WindowHistory CurrentWindow => Store?.Find(_currentEditor?.Target);
        internal string CurrentCaption { get; private set; }
        internal bool HasQueryWindow => _currentEditor?.Target != null;

        private OptionsPage _options;
        private WeakReference _currentEditor;
        private IVsMonitorSelection _monSel;
        private IVsRunningDocumentTable _rdt;
        private uint _selCookie, _rdtCookie;
        private CommandEvents _commandEvents; // keep a reference or the COM events stop firing
        private bool _testHooks;
        private readonly HashSet<string> _notified = new HashSet<string>();

        protected override async Task InitializeAsync(CancellationToken ct, IProgress<ServiceProgressData> progress)
        {
            // Nothing may escape from here: a throwing package makes SSMS show a modal "did not load correctly" dialog.
            try
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                Instance = this;
                Log.Initialize((IVsOutputWindow)await GetServiceAsync(typeof(SVsOutputWindow)));
                BundledAssemblies.Register();
                _testHooks = Environment.GetEnvironmentVariable("RESULTSHISTORY_TESTHOOKS") == "1";

                Store = new HistoryStore();
                Capture = new CaptureService(this, Store);
                _options = (OptionsPage)GetDialogPage(typeof(OptionsPage));
                _options.Applied += (s, e) => ApplyEnabled();

                var mcs = (OleMenuCommandService)await GetServiceAsync(typeof(IMenuCommandService));
                Add(mcs, 0x0100, OnToggleWindow, OnToggleWindowStatus);
                Add(mcs, 0x0101, (s, e) => ShowToolWindow(activate: true), null);
                Add(mcs, 0x0102, OnToggleEnabled, (s, e) => { var c = (OleMenuCommand)s; c.Checked = Enabled; c.Text = "Results History Enabled"; });
                Add(mcs, 0x0103, (s, e) => Store.CloseAll(CurrentWindow), null);
                // Optional argument (Command Window / automation): a file to open in the dialog straight away.
                Add(mcs, 0x0104, (s, e) => { if (_currentEditor?.Target is object ed && Enabled && !SelfDisabled) ExcelImportWindow.ShowFor(ed, CurrentCaption, ((e as OleMenuCmdEventArgs)?.InValue as string)?.Trim().Trim('"')); },
                    (s, e) => { var c = (OleMenuCommand)s; c.Visible = true; c.Enabled = _currentEditor?.Target != null && Enabled && !SelfDisabled; });
                Add(mcs, 0x0200, (s, e) => { Capture.TestFailRemaining = Limits.MaxConsecutiveFailures; Log.Info("test: next captures will fail"); }, TestStatus);
                Add(mcs, 0x0201, (s, e) => { Capture.TestSlowCopy = !Capture.TestSlowCopy; Log.Info($"test: slow copy = {Capture.TestSlowCopy}"); }, TestStatus);
                Add(mcs, 0x0202, (s, e) => DumpState(), TestStatus);
                Add(mcs, 0x0203, (s, e) => { var t = CurrentWindow?.Tabs.FirstOrDefault(); if (t != null) Store.CloseTab(t); }, TestStatus);
                // Test only: export the current window's tabs to %TEMP%\rh-testexport.xlsx, and copy its last tab as HTML.
                Add(mcs, 0x0204, (s, e) =>
                {
                    var tabs = CurrentWindow?.Tabs.ToList() ?? new List<HistoryTab>();
                    var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rh-testexport.xlsx");
                    ExcelExport.Write(path, tabs.Select(ExcelExport.Snapshot).ToList());
                    if (tabs.Count > 0) HistoryControl.CopyHtml(tabs[tabs.Count - 1]);
                    Log.Info($"test: exported {tabs.Count} tab(s) to {path}");
                }, TestStatus);
                // Test only: run the search bar on the selected tab. Argument: "term[|case|whole|filter|col=N|next|prev|close]".
                Add(mcs, 0x0205, (s, e) =>
                {
                    var spec = (e as OleMenuCmdEventArgs)?.InValue as string;
                    var control = FindToolWindow(typeof(HistoryToolWindow), 0, false)?.Content as HistoryControl;
                    Log.Info($"test: search '{spec}' -> {control?.Search.TestRun(spec) ?? "no window"}");
                }, TestStatus);

                // Test only: the import dialog's code path without the dialog. Argument: "path[;path...][|replace][|nomeasure][|surveyonly]".
                Add(mcs, 0x0207, (s, e) => Log.Info("test: import excel -> " + TestImportExcel((e as OleMenuCmdEventArgs)?.InValue as string)), TestStatus);
                // Test only: the Plan Viewer. Argument: "[tab=N][|png=path][|dock|float|close|tabs]" (see TestShowPlan).
                Add(mcs, 0x0209, (s, e) => TestShowPlan((e as OleMenuCmdEventArgs)?.InValue as string), TestStatus);

                // Test only: the Object Explorer menu and the Parquet export (see ObjectExplorerMenu.Test).
                Add(mcs, 0x020B, (s, e) => ObjectExplorerMenu.Test(this, (e as OleMenuCmdEventArgs)?.InValue as string), TestStatus);
                _monSel = (IVsMonitorSelection)await GetServiceAsync(typeof(SVsShellMonitorSelection));
                _monSel.AdviseSelectionEvents(this, out _selCookie);
                _rdt = (IVsRunningDocumentTable)await GetServiceAsync(typeof(SVsRunningDocumentTable));
                _rdt.AdviseRunningDocTableEvents(this, out _rdtCookie);

                var dte = (DTE2)await GetServiceAsync(typeof(DTE));
                _commandEvents = dte.Events.CommandEvents;
                _commandEvents.BeforeExecute += OnBeforeCommand;

                if (_monSel.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var cur) == 0 && cur is IVsWindowFrame f)
                    OnDocumentFrameActivated(f);

                // Its own try: it needs SSMS assemblies, and without them only this menu item should be missing.
                try { ObjectExplorerMenu.Attach(this); } catch (Exception ex) { Log.Error("Object Explorer menu", ex); }

                Log.Info($"loaded (enabled={Enabled}, testHooks={_testHooks})");
            }
            catch (Exception ex)
            {
                SelfDisabled = true;
                Log.Error("InitializeAsync", ex);
            }
        }

        private void Add(OleMenuCommandService mcs, int id, Action<object, EventArgs> exec, Action<object, EventArgs> status)
        {
            var cmd = new OleMenuCommand((s, e) => Guard("command " + id, () => exec(s, e)), new CommandID(CmdSet, id));
            if (status != null) cmd.BeforeQueryStatus += (s, e) => Guard("status " + id, () => status(s, e));
            if (id == 0x0104 || id == 0x0205 || id == 0x0207 || id == 0x0209 || id == 0x020B) cmd.ParametersDescription = "$";   // commands that take an argument
            mcs.AddCommand(cmd);
        }

        private static void Guard(string where, Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error(where, ex); }
        }

        internal bool TestHooks => _testHooks;

        /// <summary>Open a history tab's execution plan in the Plan Viewer (floating, large the first time).</summary>
        internal void OpenPlan(HistoryTab t) => JoinableTaskFactory.RunAsync(() => OpenPlanAsync(t)).FileAndForget("ResultsHistory/OpenPlan");

        private async System.Threading.Tasks.Task<PlanViewerToolWindow> OpenPlanAsync(HistoryTab t)
        {
            if (t?.Plan == null) return null;
            var pane = (PlanViewerToolWindow)await FindToolWindowAsync(typeof(PlanViewerToolWindow), 0, create: true, cancellationToken: DisposalToken);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ErrorHandler.ThrowOnFailure(((IVsWindowFrame)pane.Frame).Show());
            pane.SizeLargeOnce();
            var where = string.IsNullOrEmpty(t.Owner.Caption) ? "" : " · " + t.Owner.Caption.TrimEnd('*', ' ');
            await pane.ShowPlanAsync(t.Plan.Xml, $"Run {t.Run} ({t.RunTime:HH:mm:ss}){where}", t.IsPlanOnly ? 0 : t.ResultNumber, t.ResultsInRun);
            return pane;
        }

        /// <summary>
        /// Test only. Tokens separated by "|":
        ///   tabs      log the current window's tabs and whether each has a plan
        ///   tab=N     open the plan of the tab labelled N (default: the newest tab with a plan)
        ///   png=path  after loading, save what the page shows as a PNG
        ///   dock / float   dock the viewer into the document well, or float it again
        ///   close     close the viewer
        /// Logs the page's reply ({"loaded":...} or {"error":...}), the frame mode and the window size; never plan text.
        /// </summary>
        private void TestShowPlan(string arg)
        {
            var tokens = (arg ?? "").Split('|').Select(x => x.Trim().Trim('"')).Where(x => x.Length > 0).ToList();
            string Val(string k) => tokens.Where(x => x.StartsWith(k + "=", StringComparison.OrdinalIgnoreCase)).Select(x => x.Substring(k.Length + 1)).FirstOrDefault();
            bool Has(string k) => tokens.Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase));
            var w = CurrentWindow;
            if (Has("tabs"))
            {
                Log.Info("test: plan tabs -> " + string.Join("; ", (w?.Tabs ?? new List<HistoryTab>()).Select(x => $"{x.Label} run {x.Run} {(x.Plan == null ? "no plan" : x.Plan.Kind + " plan " + x.Plan.Xml.Length.ToString("N0") + " chars")}")));
                return;
            }
            if (Val("historyshot") is string shot)
            {
                // Render the Results History window (selected tab) to a PNG: the session running the tests cannot take screenshots.
                var hw = FindToolWindow(typeof(HistoryToolWindow), 0, false)?.Content as HistoryControl;
                if (hw == null) { Log.Info("test: history shot -> no window"); return; }
                if (Val("select") is string sel) hw.TestSelect(sel);
                hw.UpdateLayout();
                double wd = Math.Max(1, hw.ActualWidth), ht = Math.Max(1, hw.ActualHeight);
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)wd, (int)ht, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                var dv = new System.Windows.Media.DrawingVisual();
                using (var dc = dv.RenderOpen()) { dc.DrawRectangle(new System.Windows.Media.VisualBrush(hw), null, new System.Windows.Rect(0, 0, wd, ht)); }
                bmp.Render(dv);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using (var fs = System.IO.File.Create(shot)) enc.Save(fs);
                Log.Info($"test: history shot -> {wd:N0}x{ht:N0} saved");
                return;
            }
            if (Has("close") || Has("dock") || Has("float"))
            {
                var p = FindToolWindow(typeof(PlanViewerToolWindow), 0, false);
                if (!(p?.Frame is IVsWindowFrame fr)) { Log.Info("test: show plan -> no viewer window"); return; }
                if (Has("close")) { Log.Info("test: show plan -> close hr=" + fr.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave)); return; }
                var g = Guid.Empty;
                var hr = fr.SetFramePos(Has("dock") ? VSSETFRAMEPOS.SFP_fTab : VSSETFRAMEPOS.SFP_fFloat, ref g, 0, 0, 0, 0);
                Log.Info($"test: show plan -> {(Has("dock") ? "dock" : "float")} hr={hr} {DescribeViewer(p)}");
                return;
            }
            var n = Val("tab");
            var tab = n != null ? w?.Tabs.FirstOrDefault(x => x.Number.ToString() == n) : w?.Tabs.LastOrDefault(x => x.Plan != null);
            if (tab?.Plan == null) { Log.Info("test: show plan -> no tab with a plan"); return; }
            var png = Val("png");
            JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var loaded = new System.Threading.Tasks.TaskCompletionSource<string>();
                    Action<string> onLoaded = j => loaded.TrySetResult(j);
                    PlanViewerToolWindow.Loaded += onLoaded;
                    PlanViewerToolWindow pane;
                    try
                    {
                        pane = await OpenPlanAsync(tab);
                        var done = await System.Threading.Tasks.Task.WhenAny(loaded.Task, System.Threading.Tasks.Task.Delay(20000));
                        await JoinableTaskFactory.SwitchToMainThreadAsync();
                        Log.Info($"test: show plan {tab.Label} -> {(done == loaded.Task ? "page reported " + loaded.Task.Result : "no reply from the page in 20 s")} after {sw.ElapsedMilliseconds} ms; {DescribeViewer(pane)}");
                    }
                    finally { PlanViewerToolWindow.Loaded -= onLoaded; }
                    if (!string.IsNullOrEmpty(png)) { await System.Threading.Tasks.Task.Delay(800); await JoinableTaskFactory.SwitchToMainThreadAsync(); await pane.CaptureAsync(png); Log.Info("test: show plan -> snapshot saved"); }
                }
                catch (Exception ex) { Log.Error("TestShowPlan", ex); }
            });
        }

        private static string DescribeViewer(ToolWindowPane p)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var fr = (IVsWindowFrame)p.Frame;
            fr.GetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, out var mode);
            var win = System.Windows.Window.GetWindow((System.Windows.DependencyObject)p.Content);
            var main = System.Windows.Application.Current?.MainWindow;
            return $"mode={(VSFRAMEMODE)(int)mode}, window={(win == null ? "none" : ReferenceEquals(win, main) ? "SSMS main" : $"{win.ActualWidth:N0}x{win.ActualHeight:N0}")}, SSMS={main?.ActualWidth:N0}x{main?.ActualHeight:N0}";
        }
        private void TestStatus(object s, EventArgs e) { var c = (OleMenuCommand)s; c.Enabled = c.Supported = _testHooks; }

        // ------------------------------------------------------------------ active query window

        public int OnElementValueChanged(uint elementid, object varValueOld, object varValueNew)
        {
            Guard("selection", () =>
            {
                if (elementid == (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame && varValueNew is IVsWindowFrame f)
                    OnDocumentFrameActivated(f);
            });
            return VSConstants.S_OK;
        }

        private void OnDocumentFrameActivated(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view);
            if (!IsSqlEditor(view)) return;   // non-query documents do not change what is shown
            frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var caption);
            _currentEditor = new WeakReference(view);
            CurrentCaption = caption as string;
            var w = Store.Find(view);
            if (w != null) w.Caption = CurrentCaption;
            Store.Raise(w);
        }

        private static bool IsSqlEditor(object o)
        {
            for (var t = o?.GetType(); t != null; t = t.BaseType)
                if (t.FullName == SsmsInternals.EditorTypeName) return true;
            return false;
        }

        internal void OnWindowClosed(WindowHistory w)
        {
            if (ReferenceEquals(_currentEditor?.Target, w.Editor)) { _currentEditor = null; CurrentCaption = null; }
            Store.Raise(null);
        }

        public int OnSelectionChanged(IVsHierarchy a, uint b, IVsMultiItemSelect c, ISelectionContainer d, IVsHierarchy e, uint f, IVsMultiItemSelect g, ISelectionContainer h) => VSConstants.S_OK;
        public int OnCmdUIContextChanged(uint dwCmdUICookie, int fActive) => VSConstants.S_OK;

        // ------------------------------------------------------------------ protect SSMS's temp files

        private void OnBeforeCommand(string guid, int id, object customIn, object customOut, ref bool cancelDefault)
        {
            try
            {
                if (Capture == null || !Capture.HasPending) return;
                // 0x4/0x5 = the toolbar's database drop-down (cmdidServerDBs / cmdidServerDBsHandler), which SSMS
                // refreshes after every run; it never touches result storage. Every other SQL Editor command stops copies.
                if (string.Equals(guid, SqlEditorCmdSet, StringComparison.OrdinalIgnoreCase) && id != 0x4 && id != 0x5)
                {
                    Log.Info($"SQL Editor command 0x{id:X} with a background copy running: stopping it");
                    Capture.CancelAll("Stopped because the next query (or another SQL Editor command) started.");
                }
            }
            catch (Exception ex) { Log.Error("BeforeExecute", ex); }
        }

        public int OnBeforeLastDocumentUnlock(uint docCookie, uint lockType, uint readLocks, uint editLocks)
        {
            Guard("rdt", () =>
            {
                if (Capture == null || !Capture.HasPending) return;
                const string reason = "Stopped because its query window was closing.";
                var editors = EditorsForDocument(docCookie);
                if (editors == null) Capture.CancelAll(reason);          // could not tell: be safe
                else foreach (var ed in editors) Capture.CancelFor(ed, reason);
            });
            return VSConstants.S_OK;
        }

        /// <summary>SQL editors shown in frames of this document, or null if the frames could not be enumerated.</summary>
        private List<object> EditorsForDocument(uint docCookie)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var shell = (IVsUIShell)GetService(typeof(SVsUIShell));
                if (shell == null || ErrorHandler.Failed(shell.GetDocumentWindowEnum(out var frames))) return null;
                var result = new List<object>();
                var one = new IVsWindowFrame[1];
                while (frames.Next(1, one, out var fetched) == VSConstants.S_OK && fetched == 1)
                {
                    one[0].GetProperty((int)__VSFPROPID.VSFPROPID_DocCookie, out var c);
                    if (c is int ci && unchecked((uint)ci) == docCookie || c is uint cu && cu == docCookie)
                    {
                        one[0].GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view);
                        if (IsSqlEditor(view)) result.Add(view);
                    }
                }
                return result;
            }
            catch (Exception ex) { Log.Error("EditorsForDocument", ex); return null; }
        }
        public int OnAfterFirstDocumentLock(uint docCookie, uint lockType, uint readLocks, uint editLocks) => VSConstants.S_OK;
        public int OnAfterSave(uint docCookie) => VSConstants.S_OK;
        public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;
        public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame) => VSConstants.S_OK;
        public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;

        // ------------------------------------------------------------------ commands

        private void OnToggleWindowStatus(object sender, EventArgs e)
        {
            var cmd = (OleMenuCommand)sender;
            var editor = _currentEditor?.Target;
            cmd.Visible = true;
            cmd.Enabled = editor != null && IsActive;
            cmd.Checked = editor != null && IsActive && (Store.Find(editor)?.HistoryOn ?? false);
        }

        private void OnToggleWindow(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var editor = _currentEditor?.Target;
            if (editor == null || !IsActive) return;
            var w = Store.GetOrAdd(editor);
            w.Caption = CurrentCaption;
            if (!w.HistoryOn)
            {
                if (!Capture.Hook(w)) return;
                w.HistoryOn = true;
                ShowToolWindow(activate: false);
            }
            else
            {
                w.HistoryOn = false;
                Capture.Unhook(w);
            }
            Log.Info($"window {w.Id}: history {(w.HistoryOn ? "on" : "off")}");
            Store.Raise(w);
        }

        private void OnToggleEnabled(object sender, EventArgs e)
        {
            _options.Enabled = !_options.Enabled;
            _options.SaveSettingsToStorage();
            ApplyEnabled();
        }

        /// <summary>Kill switch takes effect immediately.</summary>
        private void ApplyEnabled()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!Enabled)
            {
                Capture.UnhookAll("Stopped because Results History was turned off.");
                Store.ClearEverything();
                ValueViewer.CloseAll();
                Log.Info("disabled by user: all hooks removed, history cleared");
            }
            else Log.Info("enabled by user");
            Store.Raise(null);
        }

        /// <summary>Drop every captured tab in every query window (history toggles and hooks stay as they are).</summary>
        internal void PurgeAllHistory(string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Store == null) return;
            ValueViewer.CloseAll();
            Capture?.CancelAll("Stopped because the history was cleared.");
            long bytes = Store.TotalBytes;
            int tabs = 0;
            foreach (var w in Store.Windows.ToList())
            {
                tabs += w.Tabs.Count;
                Store.CloseAll(w);
                w.TabCounter = 0;
                w.RunCounter = 0;
                w.Status = null;
            }
            Log.Info($"{reason}: purged {tabs} tab(s), about {bytes:N0} bytes");
            Store.Raise(null);
        }

        internal void SelfDisable(string message)
        {
            if (SelfDisabled) return;
            SelfDisabled = true;
            try { Capture.UnhookAll("Stopped because Results History turned itself off."); } catch (Exception ex) { Log.Error("SelfDisable", ex); }
            Log.Info("self-disabled: " + message);
            Notify("selfdisable", message);
            Store.Raise(null);
        }

        internal void ShowToolWindow(bool activate)
        {
            JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var pane = await FindToolWindowAsync(typeof(HistoryToolWindow), 0, create: true, cancellationToken: DisposalToken);
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (pane?.Frame is IVsWindowFrame frame)
                        ErrorHandler.ThrowOnFailure(activate ? frame.Show() : frame.ShowNoActivate());
                }
                catch (Exception ex) { Log.Error("ShowToolWindow", ex); }
            });
        }

        /// <summary>One non-blocking notice per key per session (info bar on the main window).</summary>
        internal void Notify(string key, string message)
        {
            if (!_notified.Add(key)) return;
            JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    var shell = (IVsShell)await GetServiceAsync(typeof(SVsShell));
                    var factory = (IVsInfoBarUIFactory)await GetServiceAsync(typeof(SVsInfoBarUIFactory));
                    if (shell != null && factory != null &&
                        ErrorHandler.Succeeded(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var hostObj)) &&
                        hostObj is IVsInfoBarHost host)
                    {
                        host.AddInfoBar(factory.CreateInfoBar(new InfoBarModel(message, KnownMonikers.StatusWarning, isCloseButtonVisible: true)));
                    }
                }
                catch (Exception ex) { Log.Error("Notify", ex); }
            });
        }

        /// <summary>
        /// Test hook: survey a file (or Parquet files separated by ';', or a folder), use the default temp names, load
        /// every loadable sheet (synchronously). Options after '|': replace, nomeasure, surveyonly.
        /// </summary>
        private string TestImportExcel(string arg)
        {
            var parts = (arg ?? "").Split('|');
            var paths = parts[0].Split(';').Select(p => p.Trim().Trim('"')).Where(p => p.Length > 0).ToArray();
            bool replace = parts.Skip(1).Any(p => p.Trim() == "replace");
            bool measure = !parts.Skip(1).Any(p => p.Trim() == "nomeasure");
            bool surveyOnly = parts.Skip(1).Any(p => p.Trim() == "surveyonly");
            var conn = SsmsInternals.GetWindowConnection(_currentEditor?.Target, out var why);
            if (conn == null) return "no connection: " + why;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var source = ImportFile.Read(paths, measure, CancellationToken.None);
            var sheets = source.Sheets;
            var sb = new StringBuilder();
            foreach (var s in sheets)
                sb.Append($"\n  sheet '{s.Sheet}' -> {ImportFile.DefaultTempName(s)}: header row {s.HeaderRow}, {s.Rows:N0} rows, " +
                          (s.Loadable ? string.Join(", ", s.Columns.Select(c => $"{c.SourceText}:{c.Name} {c.SqlType}")) + (s.Note != null ? " NOTE " + s.Note : "") : "SKIPPED " + s.Problem));
            if (surveyOnly) return $"surveyed in {sw.ElapsedMilliseconds} ms" + sb;
            var jobs = sheets.Where(s => s.Loadable).Select(s => new TempTableLoader.Job { Info = s, TempName = ImportFile.DefaultTempName(s) }).ToList();
            var problem = TempTableLoader.Preflight(conn, jobs, replace);
            if (problem != null) return "preflight: " + problem + sb;
            sw.Restart();
            TempTableLoader.Run(conn, source.Open, jobs, replace, CancellationToken.None);
            foreach (var j in jobs) sb.Append($"\n  {j.TempName}: {j.Result}");
            return $"done in {sw.ElapsedMilliseconds} ms" + sb;
        }

        private void DumpState()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"STATE enabled={Enabled} selfDisabled={SelfDisabled} internalsFailed={Capture.InternalsFailed} pending={Capture.PendingCount} totalBytes={Store.TotalBytes:N0}");
            sb.AppendLine($"  current window: {CurrentWindow?.Id.ToString() ?? "(none)"} '{CurrentCaption}'");
            foreach (var w in Store.Windows)
            {
                sb.AppendLine($"  window {w.Id} '{w.Caption}' history={(w.HistoryOn ? "on" : "off")} runs={w.RunCounter} tabs={w.Tabs.Count} status='{w.Status}'");
                foreach (var t in w.Tabs)
                    sb.AppendLine($"    [{t.Label}] {t.Details} | cols={t.Columns.Length} rows={t.Rows.Count}/{t.TotalRows} state={t.State} truncated={t.Truncated} bytes={t.EstimatedBytes:N0} types={string.Join(",", t.ColumnTypes)}");
            }
            Log.Info(sb.ToString());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    Capture?.CancelAll("SSMS is closing.");
                    if (_commandEvents != null) _commandEvents.BeforeExecute -= OnBeforeCommand;
                    if (_selCookie != 0) _monSel?.UnadviseSelectionEvents(_selCookie);
                    if (_rdtCookie != 0) _rdt?.UnadviseRunningDocTableEvents(_rdtCookie);
                }
                catch (Exception ex) { Log.Error("Dispose", ex); }
            }
            base.Dispose(disposing);
        }
    }
}
