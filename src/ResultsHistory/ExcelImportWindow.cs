using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>
    /// "Load Excel into Temp Tables": drop (or browse to) a workbook, review one temp table per sheet, rename,
    /// then create them in the query window's own session. Modal over SSMS, so no query can start in the window
    /// while its connection is in use. The file is read into memory; nothing is written to disk.
    /// </summary>
    internal sealed class ExcelImportWindow : Window
    {
        private sealed class SheetRow : INotifyPropertyChanged
        {
            private bool _include; private string _temp, _status;
            public ExcelImport.SheetInfo Info { get; set; }
            public string Sheet => Info.Sheet;
            public bool Loadable => Info.Loadable;
            public string RowsText => Info.Loadable ? Info.Rows.ToString("N0") : "";
            public string ColumnsText => Info.Loadable ? Info.Columns.Count.ToString("N0") : "";
            public bool Include { get => _include; set { _include = value; Changed(nameof(Include)); } }
            public string TempName { get => _temp; set { _temp = value; Changed(nameof(TempName)); } }
            public string Status { get => _status; set { _status = value; Changed(nameof(Status)); } }
            public event PropertyChangedEventHandler PropertyChanged;
            private void Changed(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        }

        private const string DropHint = "Drop an Excel or CSV file here (.xlsx, .xlsm, .xlsb, .xls, .csv, .tsv, .txt)";

        private readonly object _editor;
        private readonly ObservableCollection<SheetRow> _sheets = new ObservableCollection<SheetRow>();
        private readonly TextBlock _dropText, _status, _columnsLabel;
        private readonly DataGrid _sheetGrid, _columnGrid;
        private readonly CheckBox _replace;
        private readonly Button _browse, _create, _copySelects, _close;
        private byte[] _file;
        private string _path;
        private CancellationTokenSource _cts;
        private bool _busy;
        private List<string> _created = new List<string>();

        public static void ShowFor(object editor, string caption, string file = null)
        {
            var conn = SsmsInternals.GetWindowConnection(editor, out var why);
            if (conn == null) { MessageBox.Show(why, "Load Excel or CSV into Temp Tables", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            var w = new ExcelImportWindow(editor, caption, conn as DbConnection);
            if (!string.IsNullOrEmpty(file)) w.Loaded += (s, e) => { if (ImportFile.Supported(file)) w.LoadFile(file); };
            w.ShowDialog();
        }

        private ExcelImportWindow(object editor, string caption, DbConnection conn)
        {
            _editor = editor;
            Title = "Load Excel or CSV into Temp Tables - " + (caption ?? "query window");
            Width = 900; Height = 640; MinWidth = 600; MinHeight = 420;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current?.MainWindow; } catch { }
            var theme = Theme.Create();
            if (theme != null) Resources.MergedDictionaries.Add(theme);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            var root = new DockPanel { Margin = new Thickness(12) };

            // --- who the tables are for
            var intro = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            intro.Inlines.Add(new Run("Each sheet (or the CSV file) becomes a temp table in this query window's session"));
            if (conn != null) intro.Inlines.Add(new Run($" ({conn.DataSource}, database {conn.Database})"));
            intro.Inlines.Add(new Run(". Only #temp tables are created; they disappear when the window disconnects or closes."));
            DockPanel.SetDock(intro, Dock.Top);
            root.Children.Add(intro);

            // --- drop zone
            var drop = new Grid { Height = 78, Margin = new Thickness(0, 0, 0, 10) };
            var dash = new Rectangle { StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 }, RadiusX = 4, RadiusY = 4 };
            dash.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            drop.Children.Add(dash);
            var dropInner = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _dropText = new TextBlock { Text = DropHint, VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
            _browse = MakeButton("Browse…");
            _browse.Margin = new Thickness(14, 0, 0, 0);
            _browse.Click += (s, e) => Browse();
            dropInner.Children.Add(_dropText);
            dropInner.Children.Add(_browse);
            drop.Children.Add(dropInner);
            DockPanel.SetDock(drop, Dock.Top);
            root.Children.Add(drop);

            // --- bottom: options, status, buttons
            var bottom = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Right);
            _copySelects = MakeButton("Copy SELECT statements");
            _copySelects.IsEnabled = false;
            _copySelects.ToolTip = "Copy SELECT TOP (10) * FROM <table>; for each temp table created";
            _copySelects.Click += (s, e) => HistoryControl.CopyText(string.Join(Environment.NewLine, _created.Select(t => "SELECT TOP (10) * FROM " + ExcelImport.Quote(t) + ";")));
            _create = MakeButton("Create temp tables");
            _create.IsEnabled = false;
            _create.IsDefault = true;
            _create.Click += (s, e) => Create();
            _close = MakeButton("Close");
            _close.IsCancel = true;
            _close.Click += (s, e) => { if (_busy) _cts?.Cancel(); else Close(); };
            buttons.Children.Add(_copySelects);
            buttons.Children.Add(_create);
            buttons.Children.Add(_close);
            bottom.Children.Add(buttons);
            var left = new StackPanel();
            _replace = new CheckBox { Content = "Replace temp tables that already exist in this session", Margin = new Thickness(0, 0, 0, 4) };
            try { _replace.SetResourceReference(StyleProperty, VsResourceKeys.CheckBoxStyleKey); } catch { }
            _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            left.Children.Add(_replace);
            left.Children.Add(_status);
            bottom.Children.Add(left);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            // --- middle: sheets, then the selected sheet's columns
            var middle = new Grid();
            middle.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
            middle.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            middle.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });

            _sheetGrid = new DataGrid
            {
                AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, CanUserReorderColumns = false,
                SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                ItemsSource = _sheets,
            };
            _sheetGrid.Columns.Add(new DataGridTemplateColumn { Header = "Load", CellTemplate = CheckTemplate(), Width = DataGridLength.SizeToHeader });
            _sheetGrid.Columns.Add(new DataGridTextColumn { Header = "Sheet", Binding = new Binding(nameof(SheetRow.Sheet)), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _sheetGrid.Columns.Add(new DataGridTemplateColumn { Header = "Temp table name", CellTemplate = NameTemplate(), Width = new DataGridLength(1.3, DataGridLengthUnitType.Star) });
            _sheetGrid.Columns.Add(new DataGridTextColumn { Header = "Rows", Binding = new Binding(nameof(SheetRow.RowsText)), IsReadOnly = true, ElementStyle = RightAligned() });
            _sheetGrid.Columns.Add(new DataGridTextColumn { Header = "Columns", Binding = new Binding(nameof(SheetRow.ColumnsText)), IsReadOnly = true, ElementStyle = RightAligned() });
            _sheetGrid.Columns.Add(new DataGridTextColumn { Header = "Status", Binding = new Binding(nameof(SheetRow.Status)), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star), ElementStyle = Wrapping() });
            _sheetGrid.SelectionChanged += (s, e) => ShowColumns(_sheetGrid.SelectedItem as SheetRow);
            Grid.SetRow(_sheetGrid, 0);
            middle.Children.Add(_sheetGrid);

            _columnsLabel = new TextBlock { Margin = new Thickness(0, 8, 0, 4), Text = "Columns" };
            Grid.SetRow(_columnsLabel, 1);
            middle.Children.Add(_columnsLabel);

            _columnGrid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            };
            _columnGrid.Columns.Add(new DataGridTextColumn { Header = "Excel column", Binding = new Binding(nameof(ExcelImport.Column.Letter)) });
            _columnGrid.Columns.Add(new DataGridTextColumn { Header = "Column name", Binding = new Binding(nameof(ExcelImport.Column.Name)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _columnGrid.Columns.Add(new DataGridTextColumn { Header = "SQL type", Binding = new Binding(nameof(ExcelImport.Column.SqlType)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            Grid.SetRow(_columnGrid, 2);
            middle.Children.Add(_columnGrid);
            root.Children.Add(middle);

            Content = root;

            AllowDrop = true;
            DragOver += (s, e) => { e.Effects = !_busy && DroppedFile(e) != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            DragEnter += (s, e) => { e.Effects = !_busy && DroppedFile(e) != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            Drop += (s, e) => { var f = DroppedFile(e); if (f != null && !_busy) LoadFile(f); e.Handled = true; };
            Closing += (s, e) => { if (_busy) { e.Cancel = true; _cts?.Cancel(); SetStatus("Cancelling…"); } };
            Closed += (s, e) => { _cts?.Cancel(); _file = null; _sheets.Clear(); };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && !_busy && !(Keyboard.FocusedElement is TextBox)) { e.Handled = true; Close(); } };
            SetStatus("Choose a file to see its sheets.");
        }

        // ------------------------------------------------------------------ file

        private static string DroppedFile(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length != 1) return null;
            return ImportFile.Supported(files[0]) ? files[0] : null;
        }

        private void Browse()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Load Excel or CSV into Temp Tables",
                Filter = ImportFile.DialogFilter,
                CheckFileExists = true,
            };
            if (dlg.ShowDialog(this) == true) LoadFile(dlg.FileName);
        }

        private void LoadFile(string path)
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _sheets.Clear(); _columnGrid.ItemsSource = null; _created.Clear();
            _create.IsEnabled = false; _copySelects.IsEnabled = false;
            _file = null;
            _path = path;
            string name = System.IO.Path.GetFileName(path);
            _dropText.Text = name + "  (drop another file to replace it)";
            SetStatus("Reading " + name + "…");

            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                byte[] bytes = null; List<ExcelImport.SheetInfo> sheets = null; string error = null;
                try
                {
                    await Task.Run(() =>
                    {
                        // Shared read: a workbook that is open in Excel still loads. Copied into memory once.
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (fs.Length > Limits.ExcelImportMaxFileBytes)
                                throw new InvalidDataException($"The file is {fs.Length / 1048576.0:N0} MB; the limit is {Limits.ExcelImportMaxFileBytes / 1048576} MB.");
                            var ms = new MemoryStream((int)fs.Length);
                            fs.CopyTo(ms);
                            bytes = ms.ToArray();
                        }
                        sheets = ImportFile.Survey(bytes, path, ct);
                    });
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { error = ExcelImport.FirstLine((ex.InnerException ?? ex).Message); }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ct.IsCancellationRequested || !IsLoaded) return;
                if (error != null) { SetStatus("Could not read " + name + ": " + error); _dropText.Text = DropHint; return; }

                _file = bytes;
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var info in sheets)
                {
                    string temp = ImportFile.DefaultTempName(info);
                    for (int n = 2; !used.Add(temp); n++) temp = ImportFile.DefaultTempName(info) + "_" + n;
                    _sheets.Add(new SheetRow { Info = info, Include = info.Loadable, TempName = temp, Status = info.Loadable ? "Ready" : "Skipped: " + info.Problem });
                }
                if (_sheets.Count > 0) _sheetGrid.SelectedIndex = 0;
                int ready = sheets.Count(s => s.Loadable);
                _create.IsEnabled = ready > 0;
                SetStatus(sheets.Count == 0 ? "No visible sheets in " + name + "."
                    : (CsvImport.IsCsv(path) ? (ready > 0 ? $"{name}: {sheets[0].Rows:N0} rows, {sheets[0].Columns.Count} columns. Check the name, then Create temp tables." : $"{name} can't be loaded.") : $"{name}: {sheets.Count} sheet(s), {ready} can be loaded. Check the names, then Create temp tables."));
                Log.Info($"file import: read a file with {sheets.Count} sheet(s), {ready} loadable");
            }).FileAndForget("ResultsHistory/ExcelImport/Read");
        }

        private void ShowColumns(SheetRow row)
        {
            _columnGrid.ItemsSource = row?.Info.Columns;
            _columnsLabel.Text = row == null ? "Columns" : row.Loadable ? $"Columns in \"{row.Sheet}\" and their SQL types" : $"\"{row.Sheet}\" is skipped: {row.Info.Problem}";
        }

        // ------------------------------------------------------------------ create

        private void Create()
        {
            if (_busy || _file == null) return;
            _sheetGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var chosen = _sheets.Where(r => r.Include && r.Loadable).ToList();
            if (chosen.Count == 0) { SetStatus("Tick at least one sheet to load."); return; }

            // Names: valid local temp names, no duplicates.
            bool bad = false;
            foreach (var r in chosen)
            {
                var why = ExcelImport.ValidateTempName(r.TempName);
                if (why != null) { r.Status = why; bad = true; }
            }
            foreach (var g in chosen.GroupBy(r => r.TempName ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var r in g) { r.Status = "The same name is used for more than one sheet."; bad = true; }
            if (bad) { SetStatus("Fix the temp table names marked in Status."); return; }

            var conn = SsmsInternals.GetWindowConnection(_editor, out var whyNot);
            if (conn == null) { SetStatus(whyNot); return; }

            var jobs = chosen.Select(r => new TempTableLoader.Job { Info = r.Info, TempName = r.TempName }).ToList();
            bool replace = _replace.IsChecked == true;
            foreach (var r in _sheets) if (r.Include && r.Loadable) r.Status = "Waiting…";
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var open = ImportFile.Opener(_file, _path);
            SetBusy(true);
            SetStatus("Checking the session…");

            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (s, e) => ShowProgress(chosen, jobs), Dispatcher);
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string problem = null;
                try
                {
                    problem = await Task.Run(() => TempTableLoader.Preflight(conn, jobs, replace));
                    if (problem == null)
                    {
                        timer.Start();
                        await Task.Run(() => TempTableLoader.Run(conn, open, jobs, replace, ct));
                    }
                }
                catch (Exception ex) { problem = "Failed: " + ExcelImport.FirstLine((ex.InnerException ?? ex).Message); }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                timer.Stop();
                SetBusy(false);
                if (problem != null)
                {
                    foreach (var r in chosen) r.Status = "Ready";
                    SetStatus(problem);
                    return;
                }
                ShowProgress(chosen, jobs);
                _created = jobs.Where(j => j.Ok).Select(j => j.TempName).ToList();
                _copySelects.IsEnabled = _created.Count > 0;
                int failed = jobs.Count(j => !j.Ok);
                SetStatus(_created.Count == 0 ? "No temp tables were created."
                    : $"Created {_created.Count} temp table(s): {string.Join(", ", _created)}. Query them in this window, e.g. SELECT TOP (10) * FROM {ExcelImport.Quote(_created[0])};" +
                      (failed > 0 ? $"  {failed} sheet(s) not loaded; see Status." : ""));
                Log.Info($"file import: created {_created.Count} temp table(s), {jobs.Where(j => j.Ok).Sum(j => j.Rows):N0} rows, {failed} not loaded");
            }).FileAndForget("ResultsHistory/ExcelImport/Create");
        }

        private static void ShowProgress(List<SheetRow> rows, List<TempTableLoader.Job> jobs)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                var j = jobs[i];
                if (j.Done) rows[i].Status = j.Result;
                else if (j.Current is ImportRows r) rows[i].Status = $"Loading… {r.RowsRead:N0} of {j.Info.Rows:N0} rows";
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _create.IsEnabled = !busy && _file != null;
            _browse.IsEnabled = !busy;
            _replace.IsEnabled = !busy;
            _sheetGrid.IsReadOnly = busy;
            _sheetGrid.IsHitTestVisible = !busy;
            _close.Content = busy ? "Cancel" : "Close";
            if (busy) _copySelects.IsEnabled = false;
        }

        private void SetStatus(string text) => _status.Text = text;

        // ------------------------------------------------------------------ cells

        private static DataTemplate CheckTemplate()
        {
            var f = new FrameworkElementFactory(typeof(CheckBox));
            f.SetBinding(ToggleButtonIsChecked, new Binding(nameof(SheetRow.Include)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            f.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(SheetRow.Loadable)));
            f.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            f.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            f.SetValue(AutomationNameProperty, "Load this sheet");
            return new DataTemplate { VisualTree = f };
        }

        private static DataTemplate NameTemplate()
        {
            var f = new FrameworkElementFactory(typeof(TextBox));
            f.SetBinding(TextBox.TextProperty, new Binding(nameof(SheetRow.TempName)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            f.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(SheetRow.Loadable)));
            f.SetValue(AutomationNameProperty, "Temp table name");
            f.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ComboBoxBackgroundBrushKey);
            f.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ComboBoxTextBrushKey);
            f.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ComboBoxBorderBrushKey);
            f.SetResourceReference(TextBox.CaretBrushProperty, EnvironmentColors.ComboBoxTextBrushKey);
            return new DataTemplate { VisualTree = f };
        }

        private static readonly DependencyProperty ToggleButtonIsChecked = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty;
        private static readonly DependencyProperty AutomationNameProperty = System.Windows.Automation.AutomationProperties.NameProperty;

        private static Style RightAligned()
        {
            var s = new Style(typeof(TextBlock));
            s.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right));
            s.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0)));
            return s;
        }

        private static Style Wrapping()
        {
            var s = new Style(typeof(TextBlock));
            s.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            return s;
        }

        private static Button MakeButton(string text)
        {
            var b = new Button { Content = text, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), MinWidth = 80 };
            b.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            return b;
        }
    }
}
