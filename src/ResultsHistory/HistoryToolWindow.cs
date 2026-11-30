using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    [Guid("6a4c2e80-1f3b-4d5e-9a7c-0b2d4f6e8a35")]
    public sealed class HistoryToolWindow : ToolWindowPane, Microsoft.VisualStudio.Shell.Interop.IVsWindowFrameNotify3
    {
        internal const string BaseCaption = "Results History";
        private bool _closing;

        public HistoryToolWindow() : base(null)
        {
            Caption = BaseCaption;
            Content = new HistoryControl(text => { try { Caption = text; } catch { } });
        }

        public override void OnToolWindowCreated()
        {
            base.OnToolWindowCreated();
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                // Ask the frame to tell us when the user closes the window.
                ((Microsoft.VisualStudio.Shell.Interop.IVsWindowFrame)Frame).SetProperty((int)Microsoft.VisualStudio.Shell.Interop.__VSFPROPID.VSFPROPID_ViewHelper, this);
            }
            catch (Exception ex) { Log.Error("OnToolWindowCreated", ex); }
        }

        // IVsWindowFrameNotify3: closing the Results History window purges ALL history (every query window).
        // Hiding behind another tab or auto-hide is not a close.
        public int OnShow(int fShow)
        {
            try
            {
                // SSMS never destroys a tool window. Observed in SSMS 22:
                //   close (X / Window.Close):  BeforeWinHidden (10) ... then WinHidden (0)
                //   pin to auto-hide:          WinHidden (0) with no BeforeWinHidden first
                // So only a WinHidden that follows BeforeWinHidden counts as "closed". Shown resets it.
                switch (fShow)
                {
                    case (int)Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW2.FRAMESHOW_BeforeWinHidden:
                        _closing = true;
                        break;
                    case (int)Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW.FRAMESHOW_WinShown:
                        _closing = false;
                        break;
                    case (int)Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW.FRAMESHOW_WinHidden:
                    case (int)Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW.FRAMESHOW_WinClosed:
                        if (_closing) ResultsHistoryPackage.Instance?.PurgeAllHistory("Results History window closed");
                        _closing = false;
                        break;
                }
                if (fShow != (int)Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW.FRAMESHOW_WinShown)
                    Log.Info($"Results History frame OnShow({(Microsoft.VisualStudio.Shell.Interop.__FRAMESHOW)fShow})");
            }
            catch (Exception ex) { Log.Error("OnShow", ex); }
            return Microsoft.VisualStudio.VSConstants.S_OK;
        }
        public int OnMove(int x, int y, int w, int h) => Microsoft.VisualStudio.VSConstants.S_OK;
        public int OnSize(int x, int y, int w, int h) => Microsoft.VisualStudio.VSConstants.S_OK;
        public int OnDockableChange(int fDockable, int x, int y, int w, int h) => Microsoft.VisualStudio.VSConstants.S_OK;
        public int OnClose(ref uint pgrfSaveOptions) => Microsoft.VisualStudio.VSConstants.S_OK;
    }

    /// <summary>
    /// Shows the tabs of the last active query window. Built in code; colours come from SSMS's theme.
    /// Every handler is guarded.
    /// </summary>
    internal sealed class HistoryControl : DockPanel
    {
        private readonly Action<string> _setCaption;
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(6, 4, 6, 4), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        private readonly TabControl _tabs = new TabControl();
        private readonly Dictionary<long, (TabItem item, int version, CopyState state)> _items = new Dictionary<long, (TabItem, int, CopyState)>();
        private object _shownEditor;

        public HistoryControl(Action<string> setCaption)
        {
            _setCaption = setCaption;
            var theme = Theme.Create();
            if (theme != null) Resources.MergedDictionaries.Add(theme);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            // Status line only takes space when there is something to say (Close / Close All live on the tab's right-click menu).
            DockPanel.SetDock(_status, Dock.Top);
            Children.Add(_status);
            Children.Add(_tabs);

            Loaded += (s, e) => Guard(() =>
            {
                var p = ResultsHistoryPackage.Instance;
                if (p?.Store != null) { p.Store.Changed -= OnChanged; p.Store.Changed += OnChanged; }
                Refresh();
            });
            Unloaded += (s, e) => Guard(() => { var p = ResultsHistoryPackage.Instance; if (p?.Store != null) p.Store.Changed -= OnChanged; });
        }

        private static void Guard(Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error("HistoryControl", ex); }
        }

        private void OnChanged(WindowHistory w) => Guard(Refresh);

        private void Refresh()
        {
            var p = ResultsHistoryPackage.Instance;
            if (p == null || p.Store == null) return;
            var w = p.CurrentWindow;

            _setCaption(p.HasQueryWindow && !string.IsNullOrEmpty(p.CurrentCaption)
                ? $"{HistoryToolWindow.BaseCaption} - {p.CurrentCaption}"
                : HistoryToolWindow.BaseCaption);

            string status;
            if (!p.Enabled) status = "Results History is turned off (Tools > Results History Enabled).";
            else if (p.SelfDisabled) status = "Results History turned itself off for this session. SSMS is not affected.";
            else if (p.Capture.InternalsFailed) status = "Results History is inactive: required SSMS internals were not found.";
            else if (!p.HasQueryWindow) status = "Open a query window and turn on Results History (toolbar or Query > Results To).";
            else if (w == null || !w.HistoryOn) status = "Results History is off for this query window.";
            else status = w.Status ?? (w.Tabs.Count == 0 ? "Run a query to capture its results." : "");
            _status.Text = status;
            _status.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;

            var tabs = w?.Tabs ?? new List<HistoryTab>();
            if (!ReferenceEquals(_shownEditor, w?.Editor)) { _tabs.Items.Clear(); _items.Clear(); _shownEditor = w?.Editor; }

            // remove closed tabs
            var keep = new HashSet<long>(tabs.Select(t => t.Seq));
            foreach (var seq in _items.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                _tabs.Items.Remove(_items[seq].item);
                _items.Remove(seq);
            }

            // add new tabs (newest last) and refresh changed ones
            TabItem newest = null;
            for (int i = 0; i < tabs.Count; i++)
            {
                var t = tabs[i];
                if (!_items.TryGetValue(t.Seq, out var entry))
                {
                    var item = new TabItem { Header = MakeHeader(t), Content = MakeContent(t), Tag = t, ContextMenu = MakeMenu(t), ToolTip = t.Details };
                    _tabs.Items.Insert(Math.Min(i, _tabs.Items.Count), item);
                    _items[t.Seq] = (item, t.Version, t.State);
                    newest = item;
                }
                else if (entry.version != t.Version || entry.state != t.State)
                {
                    entry.item.Content = MakeContent(t);
                    entry.item.ToolTip = t.Details;
                    _items[t.Seq] = (entry.item, t.Version, t.State);
                }
            }
            if (newest != null) _tabs.SelectedItem = newest;
            else if (_tabs.SelectedItem == null && _tabs.Items.Count > 0) _tabs.SelectedIndex = _tabs.Items.Count - 1;
        }

        private object MakeHeader(HistoryTab t)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = t.Label, VerticalAlignment = VerticalAlignment.Center });
            var close = new Button { Content = "✕", ToolTip = "Close this tab", Focusable = false };
            if (TryFindResource("TabClose") is Style s) close.Style = s;
            close.Click += (o, e) => Guard(() => ResultsHistoryPackage.Instance?.Store.CloseTab(t));
            panel.Children.Add(close);
            return panel;
        }

        private ContextMenu MakeMenu(HistoryTab t)
        {
            var menu = new ContextMenu();
            menu.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
            menu.Items.Add(Item("Copy Query Used", () => CopyText(t.QueryForClipboard)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Copy Results (Tab-separated)", () => CopyText(t.ToDelimitedText('\t'))));
            menu.Items.Add(Item("Copy Results (Comma-separated)", () => CopyText(t.ToDelimitedText(','))));
            menu.Items.Add(Item("Copy Results (Pipe-separated)", () => CopyText(t.ToDelimitedText('|'))));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Close", () => ResultsHistoryPackage.Instance?.Store.CloseTab(t)));
            menu.Items.Add(Item("Close All", () => { var p = ResultsHistoryPackage.Instance; p?.Store.CloseAll(t.Owner); }));
            return menu;
        }

        private static MenuItem Item(string header, Action action)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => Guard(action);
            return mi;
        }

        private static void CopyText(string text)
        {
            // The clipboard can be briefly locked by another process; retry a few times, never throw.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { Clipboard.SetDataObject(text, true); return; }
                catch (COMException) { System.Threading.Thread.Sleep(50); }
            }
            Log.Info("clipboard was busy; copy skipped");
        }

        private static object MakeContent(HistoryTab t)
        {
            var root = new DockPanel();
            var details = new TextBlock { Text = t.Details, Margin = new Thickness(6, 4, 6, 4), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = t.Details };
            if (t.Truncated || t.State != CopyState.Complete) details.FontWeight = FontWeights.SemiBold;
            DockPanel.SetDock(details, Dock.Top);
            root.Children.Add(details);

            var grid = new DataGrid
            {
                IsReadOnly = true,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
                HeadersVisibility = DataGridHeadersVisibility.All,
                GridLinesVisibility = DataGridGridLinesVisibility.All,
                EnableRowVirtualization = true,
                EnableColumnVirtualization = true,
                ItemsSource = t.Rows.ToArray(),
            };
            VirtualizingPanel.SetIsVirtualizing(grid, true);
            VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
            // Row numbers (1, 2, 3, ...) in the row header, like SSMS. Recycled rows get re-numbered here too.
            grid.LoadingRow += (s, e) => { try { e.Row.Header = (e.Row.GetIndex() + 1).ToString(); } catch { } };
            for (int c = 0; c < t.Columns.Length; c++)
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = new TextBlock { Text = string.IsNullOrEmpty(t.Columns[c]) ? "(No column name)" : t.Columns[c] },
                    Binding = new Binding("[" + c + "]") { Mode = BindingMode.OneTime },
                });
            root.Children.Add(grid);
            return root;
        }
    }
}
