using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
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
        private readonly SearchBar _search;
        internal SearchBar Search => _search;

        /// <summary>Test only: select the tab with this label ("Result 3", "Plan 5").</summary>
        internal void TestSelect(string label)
        {
            foreach (var o in _tabs.Items) if (o is TabItem ti && ti.Tag is HistoryTab t && string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase)) { _tabs.SelectedItem = ti; break; }
        }

        private (HistoryTab, DataGrid) CurrentTabAndGrid()
        {
            if (!(_tabs.SelectedItem is TabItem item) || !(item.Tag is HistoryTab tab)) return (null, null);
            var grid = (item.Content as Panel)?.Children.OfType<DataGrid>().FirstOrDefault();
            return (tab, grid);
        }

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

            // Search sits at the right end of the tab row (the TabControl template shows its Tag there).
            _search = new SearchBar(CurrentTabAndGrid);
            _tabs.Tag = _search;
            _tabs.SelectionChanged += (s, e) => { if (ReferenceEquals(e.OriginalSource, _tabs)) Guard(_search.Reapply); };
            PreviewKeyDown += (s, e) => Guard(() => { if (_search.HandleKey(e)) e.Handled = true; });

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
            bool selectedRebuilt = false;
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
                    if (ReferenceEquals(entry.item, _tabs.SelectedItem)) selectedRebuilt = true;
                }
            }
            if (newest != null) _tabs.SelectedItem = newest;
            else if (_tabs.SelectedItem == null && _tabs.Items.Count > 0) _tabs.SelectedIndex = _tabs.Items.Count - 1;
            // The selected tab's grid was rebuilt (more rows arrived): search it again. A tab switch re-searches via SelectionChanged.
            if (selectedRebuilt) _search.Reapply();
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
            if (t.Plan != null)
            {
                menu.Items.Add(Item("Open Execution Plan", () => ResultsHistoryPackage.Instance?.OpenPlan(t)));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(Item("Copy Query Used", () => CopyText(t.QueryForClipboard)));
            if (t.IsPlanOnly)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Close", () => ResultsHistoryPackage.Instance?.Store.CloseTab(t)));
                menu.Items.Add(Item("Close All", () => ResultsHistoryPackage.Instance?.Store.CloseAll(t.Owner)));
                return menu;
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Copy Results (Tab-separated)", () => CopyText(t.ToDelimitedText('\t'))));
            menu.Items.Add(Item("Copy Results (Comma-separated)", () => CopyText(t.ToDelimitedText(','))));
            menu.Items.Add(Item("Copy Results (Pipe-separated)", () => CopyText(t.ToDelimitedText('|'))));
            menu.Items.Add(Item($"Copy Results as HTML Table (first {Limits.HtmlMaxRows:N0} rows)", () => CopyHtml(t)));
            menu.Items.Add(new Separator());
            var export = new MenuItem { Header = "Export to Excel" };
            export.Items.Add(Item("This Result…", () => ExportToExcel(new[] { t }, $"{t.Label}.xlsx")));
            export.Items.Add(Item("All Results for This Query Window…", () => ExportToExcel(t.Owner.Tabs.Where(x => !x.IsPlanOnly).ToList(), "Results History.xlsx")));
            menu.Items.Add(export);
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

        internal static void CopyText(string text) => SetClipboard(text);

        /// <summary>
        /// HTML table: Outlook, Word and Teams paste a formatted table; plain-text programs paste the HTML markup.
        /// HTML goes on the clipboard in the CF_HTML format, whose header holds UTF-8 byte offsets.
        /// </summary>
        internal static void CopyHtml(HistoryTab t)
        {
            var table = t.ToHtmlTable(out int rows);
            const string header = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
            const string pre = "<html><head><meta charset=\"utf-8\"></head><body>\r\n<!--StartFragment-->";
            const string post = "<!--EndFragment-->\r\n</body></html>";
            var utf8 = new System.Text.UTF8Encoding(false);
            int headerLen = string.Format(header, 0, 0, 0, 0).Length;   // ASCII, so chars == bytes
            int startFragment = headerLen + utf8.GetByteCount(pre);
            int endFragment = startFragment + utf8.GetByteCount(table);
            int endHtml = endFragment + utf8.GetByteCount(post);
            var cfHtml = string.Format(header, headerLen, endHtml, startFragment, endFragment) + pre + table + post;

            var data = new DataObject();
            data.SetData(DataFormats.Html, new System.IO.MemoryStream(utf8.GetBytes(cfHtml)));
            // Plain-text targets (Notepad, code editors, web forms) get the HTML markup itself, not tab-separated text.
            data.SetData(DataFormats.UnicodeText, table);
            SetClipboard(data);
        }

        /// <summary>
        /// Save dialog, then write the workbook on a background thread (one sheet per tab). This is the only place the
        /// extension writes result data to disk, and only to the file the user picked.
        /// </summary>
        private static void ExportToExcel(IList<HistoryTab> tabs, string fileName)
        {
            if (tabs.Count == 0) return;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export to Excel",
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                DefaultExt = ".xlsx",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = fileName,
            };
            if (dlg.ShowDialog(Application.Current?.MainWindow) != true) return;
            var path = dlg.FileName;
            var sheets = tabs.Select(ExcelExport.Snapshot).ToList();   // snapshot on the UI thread
            bool partial = tabs.Any(x => x.State == CopyState.Loading);
            SetStatusBar("Results History: exporting to Excel…");

            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Exception error = null;
                try { await System.Threading.Tasks.Task.Run(() => ExcelExport.Write(path, sheets)); } catch (Exception ex) { error = ex; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (error == null)
                {
                    Log.Info($"exported {sheets.Count} result(s) to Excel");
                    SetStatusBar($"Results History: exported {sheets.Count} result{(sheets.Count == 1 ? "" : "s")} to {System.IO.Path.GetFileName(path)}" +
                                 (partial ? " (rows still being copied were not included)" : ""));
                }
                else
                {
                    Log.Error("Excel export", error);
                    SetStatusBar("");
                    MessageBox.Show(Application.Current?.MainWindow, $"The export failed:\n\n{error.Message}\n\nIf the file is open in Excel, close it and try again.",
                        "Results History", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }).FileAndForget("ResultsHistory/ExcelExport");
        }

        private static void SetStatusBar(string text)
        {
            try { (Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsStatusbar)) as Microsoft.VisualStudio.Shell.Interop.IVsStatusbar)?.SetText(text); }
            catch { }
        }

        private static void SetClipboard(object data)
        {
            // The clipboard can be briefly locked by another process; retry a few times, never throw.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { Clipboard.SetDataObject(data, true); return; }
                catch (COMException) { System.Threading.Thread.Sleep(50); }
            }
            Log.Info("clipboard was busy; copy skipped");
        }

        /// <summary>"Execution plan" button for a tab whose run kept a plan.</summary>
        private static Button PlanButton(HistoryTab t, string text)
        {
            var b = new Button
            {
                Content = text,
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(6, 3, 6, 3),
                ToolTip = $"Open this run's {t.Plan.Kind} execution plan in the Plan Viewer",
            };
            b.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            b.Click += (s, e) => Guard(() => ResultsHistoryPackage.Instance?.OpenPlan(t));
            return b;
        }

        /// <summary>A run with a plan and no result sets: what ran, and a button to open the plan.</summary>
        private static object MakePlanOnlyContent(HistoryTab t)
        {
            var root = new DockPanel();
            var details = new TextBlock { Text = t.Details, Margin = new Thickness(6, 4, 6, 4), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = t.Details };
            DockPanel.SetDock(details, Dock.Top);
            root.Children.Add(details);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 6, 6, 8) };
            bar.Children.Add(PlanButton(t, "Open Execution Plan"));
            bar.Children.Add(new TextBlock
            {
                Text = t.Plan.Actual ? "This run returned no result sets. Its actual execution plan was kept." : "SSMS showed an estimated plan for this run; the query was not executed.",
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Opacity = 0.8,
            });
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);
            var query = new TextBox
            {
                Text = t.QueryText ?? "", IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(6, 0, 6, 6), BorderThickness = new Thickness(1),
            };
            query.SetResourceReference(Control.ForegroundProperty, Microsoft.VisualStudio.PlatformUI.EnvironmentColors.ToolWindowTextBrushKey);
            query.SetResourceReference(Control.BackgroundProperty, Microsoft.VisualStudio.PlatformUI.EnvironmentColors.ToolWindowBackgroundBrushKey);
            query.SetResourceReference(Control.BorderBrushProperty, Microsoft.VisualStudio.PlatformUI.EnvironmentColors.ToolWindowBorderBrushKey);
            root.Children.Add(query);
            return root;
        }

        private static object MakeContent(HistoryTab t)
        {
            if (t.IsPlanOnly) return MakePlanOnlyContent(t);
            var root = new DockPanel();
            var top = new DockPanel();
            var details = new TextBlock { Text = t.Details, Margin = new Thickness(6, 4, 6, 4), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = t.Details, VerticalAlignment = VerticalAlignment.Center };
            if (t.Truncated || t.State != CopyState.Complete) details.FontWeight = FontWeights.SemiBold;
            if (t.Plan != null) { var pb = PlanButton(t, "Execution Plan"); DockPanel.SetDock(pb, Dock.Right); top.Children.Add(pb); }
            top.Children.Add(details);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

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
            // Row numbers (1, 2, 3, ...) in the row header, like SSMS: the row's position in the result, so they stay
            // correct when the grid is sorted or filtered by search. Recycled rows get re-numbered here too.
            var rowNumber = new Dictionary<object, int>(t.Rows.Count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < t.Rows.Count; i++) rowNumber[t.Rows[i]] = i + 1;
            grid.LoadingRow += (s, e) => { try { e.Row.Header = rowNumber.TryGetValue(e.Row.Item, out var n) ? n.ToString() : ""; } catch { } };
            for (int c = 0; c < t.Columns.Length; c++)
            {
                var path = "[" + c + "]";
                var kind = t.Kinds[c];
                // Compact view: one line, shortened. The full value stays in the row and is what gets copied.
                var cellText = new FrameworkElementFactory(typeof(TextBlock));
                cellText.SetBinding(TextBlock.TextProperty, new Binding(path) { Mode = BindingMode.OneTime, Converter = new CellDisplayConverter(kind) });
                cellText.SetBinding(FrameworkElement.TagProperty, new Binding(path) { Mode = BindingMode.OneTime, Converter = new CellLinkConverter(kind) });
                cellText.SetValue(FrameworkElement.StyleProperty, LinkStyle);
                grid.Columns.Add(new DataGridTemplateColumn
                {
                    Header = new TextBlock { Text = string.IsNullOrEmpty(t.Columns[c]) ? "(No column name)" : t.Columns[c], ToolTip = string.IsNullOrEmpty(t.ColumnTypes[c]) ? null : t.ColumnTypes[c] },
                    CellTemplate = new DataTemplate { VisualTree = cellText },
                    SortMemberPath = path,
                    MaxWidth = Limits.MaxInitialColumnWidth,   // lifted after the first layout, see below
                    ClipboardContentBinding = new Binding(path) { Mode = BindingMode.OneTime },
                });
            }
            // Columns size to their content but start no wider than MaxInitialColumnWidth (like SSMS's grid).
            // After the first layout, fix each width and lift the cap, so the user can still drag a column wider
            // and columns don't jump around as longer rows scroll into view.
            // Only do this once, and only while the grid is really on screen: in a batch each new result tab is
            // selected in turn, so earlier grids load and are swapped out again before ContextIdle. Their columns
            // then report tiny widths, and fixing those shrank every column. Try again at the next Loaded instead.
            RoutedEventHandler fixWidths = null;
            fixWidths = (s, e) => grid.Dispatcher.BeginInvoke(new Action(() => Guard(() =>
            {
                if (!grid.IsLoaded || !grid.IsVisible || grid.ActualWidth <= 0) return;
                grid.Loaded -= fixWidths;
                foreach (var col in grid.Columns)
                {
                    var w = col.ActualWidth;
                    if (w <= 0) continue;
                    col.MaxWidth = double.PositiveInfinity;
                    col.Width = new DataGridLength(w);
                }
            })), System.Windows.Threading.DispatcherPriority.ContextIdle);
            grid.Loaded += fixWidths;
            // A click on a link cell opens the full value.
            grid.PreviewMouseLeftButtonUp += (s, e) => Guard(() =>
            {
                if (Keyboard.Modifiers != ModifierKeys.None) return;
                var tb = FindUp<TextBlock>(e.OriginalSource as DependencyObject);
                if (tb == null || !(tb.Tag is bool link) || !link) return;
                var cell = FindUp<DataGridCell>(tb);
                if (cell == null || !(cell.DataContext is string[] row)) return;
                int col = grid.Columns.IndexOf(cell.Column);
                if (col >= 0 && col < row.Length) ValueViewer.Show(t, col, row[col]);
            });
            // Ctrl+C / Ctrl+Insert copy the FULL values, not the shortened display.
            grid.PreviewKeyDown += (s, e) => Guard(() =>
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0 && (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
                if (ctrl && (e.Key == Key.C || e.Key == Key.Insert)) { CopySelectedCells(grid); e.Handled = true; }
            });
            grid.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
                (s, e) => { Guard(() => CopySelectedCells(grid)); e.Handled = true; },
                (s, e) => { e.CanExecute = grid.SelectedCells.Count > 0; e.Handled = true; }));
            root.Children.Add(grid);
            return root;
        }

        /// <summary>
        /// Selected cells as text: one cell = the full value exactly (line breaks kept);
        /// several cells = tab-separated rows, with line breaks inside values turned into spaces so rows stay intact.
        /// </summary>
        private static void CopySelectedCells(DataGrid grid)
        {
            var cells = grid.SelectedCells;
            if (cells.Count == 0) return;
            string Value(DataGridCellInfo ci)
            {
                int c = grid.Columns.IndexOf(ci.Column);
                return ci.Item is string[] r && c >= 0 && c < r.Length ? r[c] ?? "" : "";
            }
            if (cells.Count == 1) { CopyText(Value(cells[0])); return; }

            var byRow = cells.GroupBy(ci => ci.Item)
                             .OrderBy(g => grid.Items.IndexOf(g.Key));
            var sb = new System.Text.StringBuilder();
            foreach (var g in byRow)
            {
                if (sb.Length > 0) sb.Append("\r\n");
                sb.Append(string.Join("\t", g.OrderBy(ci => ci.Column.DisplayIndex).Select(ci => CellFormat.OneLine(Value(ci)))));
            }
            CopyText(sb.ToString());
        }

        private static T FindUp<T>(DependencyObject d) where T : DependencyObject
        {
            for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is T found) return found;
            return null;
        }

        private static Style _linkStyle;
        /// <summary>Link look (theme link colour, underline, hand cursor) for cells whose Tag is true.</summary>
        private static Style LinkStyle
        {
            get
            {
                if (_linkStyle != null) return _linkStyle;
                var s = new Style(typeof(TextBlock));
                s.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0)));
                var trig = new Trigger { Property = FrameworkElement.TagProperty, Value = true };
                trig.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension(EnvironmentColors.ControlLinkTextBrushKey)));
                trig.Setters.Add(new Setter(TextBlock.TextDecorationsProperty, TextDecorations.Underline));
                trig.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
                trig.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, "Click to see the full value"));
                s.Triggers.Add(trig);
                s.Seal();
                return _linkStyle = s;
            }
        }
    }
}
