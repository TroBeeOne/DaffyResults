using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ResultsHistory
{
    /// <summary>
    /// "Export as Parquet": confirms what will be read, from which server, and to which file, before any row is read.
    /// Cancel is the default button. Uses its own connection, opened the way Object Explorer's was and closed when done.
    /// </summary>
    internal sealed class ParquetExportWindow : Window
    {
        private readonly string _schema, _table;
        private readonly Func<IDbConnection> _connect;
        private CancellationTokenSource _cts;
        private ParquetExport.Table _info;
        private string _path;
        private bool _busy, _closed;

        private readonly TextBlock _size, _warn, _file, _status, _notesLabel;
        private readonly ItemsControl _notes;
        private readonly Button _browse, _export, _cancel, _show;

        public static void ShowFor(string server, string database, string schema, string table, Func<IDbConnection> connect)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var shell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
            shell?.EnableModeless(0);
            try { new ParquetExportWindow(server, database, schema, table, connect).ShowDialog(); }
            finally { shell?.EnableModeless(1); }
        }

        internal ParquetExportWindow(string server, string database, string schema, string table, Func<IDbConnection> connect)
        {
            _schema = schema; _table = table; _connect = connect;
            Title = "Export Table as Parquet";
            Width = 620; SizeToContent = SizeToContent.Height; MinWidth = 460; MaxHeight = 720;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current?.MainWindow; } catch { }
            var theme = Theme.Create();
            if (theme != null) Resources.MergedDictionaries.Add(theme);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            var root = new DockPanel { Margin = new Thickness(16) };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            _show = MakeButton("Show in folder"); _show.Visibility = Visibility.Collapsed;
            _show.Click += (s, e) => { try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + _path + "\""); } catch (Exception ex) { Log.Error("show in folder", ex); } };
            _export = MakeButton("Export"); _export.IsEnabled = false;
            _export.Click += (s, e) => Export();
            _cancel = MakeButton("Cancel"); _cancel.IsDefault = true; _cancel.IsCancel = true;
            _cancel.Click += (s, e) => Close();   // while exporting, Closing turns this into "cancel the export"
            buttons.Children.Add(_show); buttons.Children.Add(_export); buttons.Children.Add(_cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = schema + "." + table, FontSize = 18, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = schema + "." + table, Margin = new Thickness(0, 0, 0, 10) });
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            void row(string label, FrameworkElement value)
            {
                int n = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var l = new TextBlock { Text = label, Margin = new Thickness(0, 3, 18, 3), VerticalAlignment = VerticalAlignment.Center };
                value.Margin = new Thickness(0, 3, 0, 3);
                Grid.SetRow(l, n); Grid.SetRow(value, n); Grid.SetColumn(value, 1);
                grid.Children.Add(l); grid.Children.Add(value);
            }
            row("Server", new TextBlock { Text = server, FontWeight = FontWeights.Bold, FontSize = 15, TextWrapping = TextWrapping.Wrap });
            row("Database", new TextBlock { Text = database, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            row("Size", _size = new TextBlock { Text = "Checking…", TextWrapping = TextWrapping.Wrap });
            var fileRow = new DockPanel();
            _browse = MakeButton("Choose…"); _browse.Click += (s, e) => Browse(); _browse.IsEnabled = false;
            DockPanel.SetDock(_browse, Dock.Right);
            fileRow.Children.Add(_browse);
            fileRow.Children.Add(_file = new TextBlock { Text = "Not chosen yet", TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            row("Save to", fileRow);
            body.Children.Add(grid);

            _warn = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
            body.Children.Add(_warn);
            body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Text = "This reads the whole table, and anyone who can open the file can read its data. Rows that change during the export may be only partly captured." });
            _notesLabel = new TextBlock { Text = "Columns that change on the way out:", Margin = new Thickness(0, 10, 0, 2), FontWeight = FontWeights.SemiBold, Visibility = Visibility.Collapsed };
            body.Children.Add(_notesLabel);
            _notes = new ItemsControl { Focusable = false };
            body.Children.Add(new ScrollViewer { Content = _notes, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
            root.Children.Add(body);
            Content = root;

            Closing += (s, e) => { if (_busy) { e.Cancel = true; _cts?.Cancel(); _status.Text = "Cancelling…"; } };
            Closed += (s, e) => _closed = true;
            Loaded += (s, e) => { _cancel.Focus(); Describe(); };
        }

        private void Describe() => ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            ParquetExport.Table info = null; string error = null;
            try { await Task.Run(() => { using (var c = _connect()) info = ParquetExport.Describe(c, _schema, _table); }); }
            catch (Exception ex) { error = ExcelImport.FirstLine((ex.InnerException ?? ex).Message); }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!_closed) ShowInfo(info, error);
        }).FileAndForget("ResultsHistory/ParquetExport/Describe");

        private void ShowInfo(ParquetExport.Table info, string error)
        {
            if (error != null) { _size.Text = "Unknown"; _status.Text = "Could not read the table's details: " + error; return; }
            _info = info;
            _size.Text = info.Rows == null ? "Unknown" : $"About {info.Rows:N0} rows" + (info.Bytes > 0 ? ", " + Size(info.Bytes.Value) + " in SQL Server" : "");
            string warn = info.Rows >= Limits.ParquetExportWarnRows || info.Bytes >= Limits.ParquetExportWarnBytes
                    ? "⚠ This is a large table. The export can take a long time, slow the server for others, and write a large file."
                : info.Rows == null ? "⚠ The size of this table could not be read, so it may be large." : null;
            if (warn != null) { _warn.Text = warn; _warn.Visibility = Visibility.Visible; }
            foreach (var c in info.Columns.Where(c => c.Note != null))
                _notes.Items.Add(new TextBlock { Text = $"•  {c.Name} ({c.SqlType}): {c.Note}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) });
            if (_notes.Items.Count > 0) _notesLabel.Visibility = Visibility.Visible;
            if (info.Blocked != null) { _status.Text = "This table can't be exported. " + info.Blocked; return; }
            _browse.IsEnabled = true;
        }

        private void Browse()
        {
            var bad = System.IO.Path.GetInvalidFileNameChars();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export " + _schema + "." + _table + " as Parquet",
                Filter = "Parquet files (*.parquet)|*.parquet", DefaultExt = ".parquet", AddExtension = true, OverwritePrompt = true,
                FileName = string.Concat((_schema + "." + _table).Select(ch => bad.Contains(ch) ? '_' : ch)) + ".parquet",
            };
            if (dlg.ShowDialog(this) != true) return;
            _path = dlg.FileName;
            _file.Text = _path; _file.ToolTip = _path;
            _export.IsEnabled = true;
            _show.Visibility = Visibility.Collapsed; _status.Text = "";
        }

        private void Export()
        {
            if (_busy || _info == null || _path == null) return;
            _busy = true; _cts = new CancellationTokenSource();
            var ct = _cts.Token; var info = _info; var path = _path;
            _export.IsEnabled = _browse.IsEnabled = false;
            _status.Text = "Starting…";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<long>(n =>
            {
                if (_busy && !ct.IsCancellationRequested)
                    _status.Text = $"Exported {n:N0} rows" + (info.Rows > 0 ? $" of about {info.Rows:N0}" : "") + $"  ({sw.Elapsed:h\\:mm\\:ss})";
            });
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string result; bool ok = false;
                try
                {
                    long rows = await Task.Run(async () => { using (var c = _connect()) return await ParquetExport.RunAsync(c, info, path, progress, ct); });
                    ok = true;
                    result = $"Done: {rows:N0} rows, {Size(new System.IO.FileInfo(path).Length)}, in {sw.Elapsed.TotalSeconds:N1} seconds.";
                    Log.Info($"parquet export: {rows:N0} rows in {sw.ElapsedMilliseconds:N0} ms");
                }
                catch (OperationCanceledException) { result = "Cancelled. No file was created or changed."; Log.Info("parquet export: cancelled"); }
                catch (Exception ex) { result = "The export failed; no file was created or changed. " + ExcelImport.FirstLine((ex.InnerException ?? ex).Message); Log.Info("parquet export: failed, " + ex.GetType().Name); }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _busy = false;
                _status.Text = result;
                _browse.IsEnabled = true;
                _export.IsEnabled = !ok;   // after a success, choose a file again to export again
                _cancel.Content = ok ? "Close" : "Cancel";
                _show.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
            }).FileAndForget("ResultsHistory/ParquetExport/Run");
        }

        private static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):N1} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):N1} MB" : $"{Math.Max(1, b / 1024):N0} KB";

        private static Button MakeButton(string text)
        {
            var b = new Button { Content = text, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), MinWidth = 80 };
            b.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            return b;
        }
    }
}
