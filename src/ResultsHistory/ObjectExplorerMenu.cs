using System;
using System.Data;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.SqlServer.Management;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>
    /// "Export as Parquet…" on the right-click menu of tables in Object Explorer, through SSMS's public menu interfaces
    /// (IContextService, IMenuHandler, ToolsMenuItemBase). SSMS keeps one menu per kind of node, so the item is added
    /// once and serves every table. Everything that needs SSMS's own assemblies is in this class: if a future SSMS
    /// changes them, Attach throws, the caller logs it, and only this menu item is missing.
    /// </summary>
    internal static class ObjectExplorerMenu
    {
        private const string TableUrn = "Server/Database/Table";
        private sealed class Marker { }
        private static readonly ConditionalWeakTable<object, Marker> Added = new ConditionalWeakTable<object, Marker>();
        private static readonly object Gate = new object();
        private static bool _treeHooked;

        public static void Attach(IServiceProvider sp)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(sp.GetService(typeof(IContextService)) is IContextService ctx)) { Log.Info("Object Explorer menu: not available"); return; }
            ctx.ObjectExplorerContext.CurrentContextChanged += OnContextChanged;
        }

        /// <summary>Raised on a background thread, about 0.3 s after a node is selected.</summary>
        private static void OnContextChanged(object sender, NodesChangedEventArgs e)
        {
            try
            {
                foreach (var n in e.ChangedNodes)
                    if (n.UrnPath == TableUrn) AddTo(n);
                if (!_treeHooked)
                    ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        try { HookTree(); } catch (Exception ex) { _treeHooked = true; Log.Error("Object Explorer tree", ex); }
                    }).FileAndForget("ResultsHistory/ObjectExplorer");
            }
            catch (Exception ex) { Log.Error("Object Explorer menu", ex); }
        }

        /// <summary>The event above is too late for a quick first right-click, so also look when the mouse goes down.</summary>
        private static void HookTree()
        {
            if (_treeHooked) return;
            var tree = FindTree();
            if (tree == null) return;
            _treeHooked = true;
            tree.MouseDown += (s, e) => { if (e.Button == MouseButtons.Right) AddTo(tree.GetNodeAt(e.Location)); };
            tree.AfterSelect += (s, e) => AddTo(e.Node);
        }

        private static void AddTo(object node)
        {
            try
            {
                var handler = (node as IServiceProvider)?.GetService(typeof(IMenuHandler)) as HierarchyObject;
                if (handler == null || Added.TryGetValue(handler, out _)) return;
                var info = node as INodeInformation ?? (node as IServiceProvider).GetService(typeof(INodeInformation)) as INodeInformation;
                if (info?.UrnPath != TableUrn) return;
                lock (Gate)
                {
                    if (Added.TryGetValue(handler, out _)) return;
                    Added.Add(handler, new Marker());
                    handler.AddChild(string.Empty, new ExportItem());
                }
            }
            catch (Exception ex) { Log.Error("Object Explorer menu item", ex); }
        }

        private sealed class ExportItem : ToolsMenuItemBase, IWinformsMenuHandler
        {
            public ToolStripItem[] GetMenuItems()
            {
                var p = ResultsHistoryPackage.Instance;
                if (p == null || !p.Enabled || p.SelfDisabled || Parent?.UrnPath != TableUrn) return new ToolStripItem[0];
                var node = Parent;
                var item = new ToolStripMenuItem("Export as Parquet…");
                item.Click += (s, e) =>
                {
                    try
                    {
                        if (!Target.TryGet(node, out var t)) { Log.Info("parquet export: the selected node could not be read"); return; }
                        ParquetExportWindow.ShowFor(t.Server, t.Database, t.Schema, t.Table, t.Open);
                    }
                    catch (Exception ex) { Log.Error("Export as Parquet", ex); }
                };
                return new ToolStripItem[] { item };
            }
            protected override void Invoke() { }
            public override object Clone() => new ExportItem();
        }

        internal sealed class Target
        {
            public string Server, Database, Schema, Table;
            private SqlConnectionInfo _info;

            public static bool TryGet(INodeInformation n, out Target t)
            {
                t = null;
                // Server[@Name='x']/Database[@Name='x']/Table[@Name='x' and @Schema='x'] (quotes doubled inside names)
                var m = Regex.Match(n?.Context ?? "", @"^Server\[@Name='(?:[^']|'')*'\]/Database\[@Name='(?<db>(?:[^']|'')*)'\]/Table\[@Name='(?<t>(?:[^']|'')*)' and @Schema='(?<s>(?:[^']|'')*)'\]$");
                if (!m.Success || !(n.Connection is SqlConnectionInfo info)) return false;
                string get(string g) => m.Groups[g].Value.Replace("''", "'");
                t = new Target { Server = info.ServerName, Database = get("db"), Schema = get("s"), Table = get("t") };
                // A copy: Object Explorer's own connection settings are never changed, and its connection is not used.
                t._info = new SqlConnectionInfo(info) { DatabaseName = t.Database };
                return true;
            }

            public IDbConnection Open()
            {
                var c = _info.CreateConnectionObject();
                try
                {
                    if (c.State != ConnectionState.Open) c.Open();
                    if (!string.Equals(c.Database, Database, StringComparison.Ordinal)) c.ChangeDatabase(Database);
                    return c;
                }
                catch { c.Dispose(); throw; }
            }
        }

        // ------------------------------------------------------------------ finding the tree (window handles of this thread)

        private static TreeView FindTree()
        {
            TreeView found = null;
            EachWindow(h => { if (found == null && Control.FromHandle(h) is TreeView v && v.GetType().FullName == "Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer.ObjectExplorerControl") found = v; });
            return found;
        }

        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        private static void EachWindow(Action<IntPtr> a)
        {
            EnumProc child = (h, l) => { a(h); return true; };
            EnumThreadWindows(GetCurrentThreadId(), (h, l) => { a(h); EnumChildWindows(h, child, l); return true; }, IntPtr.Zero);
        }

        // ------------------------------------------------------------------ test hook (RESULTSHISTORY_TESTHOOKS=1 only)

        /// <summary>
        /// "connect" connects Object Explorer to localhost. "urn|shot=png" renders the dialog, "urn|dialog" opens it." selects a table, opens its menu at once and lists it.
        /// "urn|export=path[|cancel=ms]" runs the export without the dialog. "urn|shot=png" renders the dialog.
        /// </summary>
        public static void Test(IServiceProvider sp, string arg)
        {
            var oe = (IObjectExplorerService)sp.GetService(typeof(IObjectExplorerService));
            if (arg == "connect")
            {
                var u = new Microsoft.SqlServer.Management.Smo.RegSvrEnum.UIConnectionInfo { ServerName = "localhost", ServerType = new Guid("8c91a03d-f9b4-46c0-a305-b5dcc79ff907"), AuthenticationType = 0 };
                u.AdvancedOptions["TRUST_SERVER_CERTIFICATE"] = "True";
                oe.ConnectToServer((object)u);
                return;
            }
            var parts = arg.Split('|');
            string opt(string k) { foreach (var p in parts) if (p.StartsWith(k + "=")) return p.Substring(k.Length + 1); return null; }
            var node = oe.FindNode(parts[0]);
            if (node == null) { Log.Info("test: no such node"); return; }
            if (parts.Length > 1 && !Target.TryGet(node, out _)) { Log.Info("test: target not parsed"); return; }
            if (opt("export") is string path)
            {
                Target.TryGet(node, out var t);
                var cts = new CancellationTokenSource();
                if (opt("cancel") is string ms) cts.CancelAfter(int.Parse(ms));
                System.Threading.Tasks.Task.Run(async () =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        ParquetExport.Table d;
                        using (var c = t.Open()) d = ParquetExport.Describe(c, t.Schema, t.Table);
                        if (d.Blocked != null) { Log.Info("test: export blocked: " + d.Blocked); return; }
                        long peak = 0; var prog = new Progress<long>(_ => peak = Math.Max(peak, GC.GetTotalMemory(false)));
                        long before = GC.GetTotalMemory(true), rows;
                        using (var c = t.Open()) rows = await ParquetExport.RunAsync(c, d, path, prog, cts.Token);
                        var sb = new StringBuilder();
                        foreach (var x in d.Columns) if (x.Note != null) sb.Append("\n   ").Append(x.Name).Append(": ").Append(x.Note);
                        Log.Info($"test: exported {rows:N0} rows (metadata: {d.Rows:N0} rows, {d.Bytes:N0} bytes), file {new System.IO.FileInfo(path).Length:N0} bytes, {sw.ElapsedMilliseconds:N0} ms, managed peak +{(peak - before) >> 20} MB{sb}");
                    }
                    catch (Exception ex) { Log.Info($"test: export ended after {sw.ElapsedMilliseconds} ms: {ex.GetType().Name} {ex.Message}"); }
                });
                return;
            }
            if (opt("shot") is string png)
            {
                Target.TryGet(node, out var t);
                var w = new ParquetExportWindow(t.Server, t.Database, t.Schema, t.Table, t.Open) { ShowActivated = false };
                w.Show();
                Later(3000, () =>
                {
                    var el = (System.Windows.FrameworkElement)w.Content;
                    var full = new System.Windows.Rect(0, 0, w.ActualWidth, w.ActualHeight);
                    var dv = new System.Windows.Media.DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(w.Background, null, full);
                        dc.DrawRectangle(new System.Windows.Media.VisualBrush(el), null, new System.Windows.Rect(16, 16, el.ActualWidth, el.ActualHeight));
                    }
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)full.Width, (int)full.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bmp.Render(dv);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using (var fs = System.IO.File.Create(png)) enc.Save(fs);
                    w.Close(); Log.Info("test: dialog rendered");
                });
                return;
            }
            if (parts.Length > 1 && parts[1] == "dialog") { Target.TryGet(node, out var t); Later(50, () => ParquetExportWindow.ShowFor(t.Server, t.Database, t.Schema, t.Table, t.Open)); return; }
            oe.SynchronizeTree(node);
            Later(30, () =>
            {
                var tn = FindTree().SelectedNode;
                tn.GetType().GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Invoke(tn, new object[] { new System.Drawing.Point(200, 200) });
                Later(1000, () =>
                {
                    var sb = new StringBuilder();
                    EachWindow(h => { if (Control.FromHandle(h) is ToolStripDropDown d && d.Visible) { foreach (ToolStripItem i in d.Items) sb.Append(i.Text).Append("; "); d.Close(); } });
                    Log.Info("test: menu of " + tn.Text + ": " + sb);
                });
            });
        }

        private static void Later(int ms, Action a)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (s, e) => { t.Dispose(); try { a(); } catch (Exception ex) { Log.Error("test", ex); } };
            t.Start();
        }
    }
}
