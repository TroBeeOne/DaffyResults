using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>
    /// Read-only window showing one full value (XML/JSON indented, binary as hex dump). Not an SSMS document,
    /// so there is no "save changes?" prompt and nothing is written to disk. Closed when history is purged.
    /// </summary>
    internal sealed class ValueViewer : Window
    {
        private static readonly List<ValueViewer> Open = new List<ValueViewer>();

        private readonly TextBox _text;
        private readonly string _raw;

        public static void Show(HistoryTab tab, int column, string value)
        {
            try
            {
                var v = new ValueViewer(tab, column, value);
                Open.Add(v);
                v.Closed += (s, e) => Open.Remove(v);
                v.Show();
            }
            catch (Exception ex) { Log.Error("ValueViewer", ex); }
        }

        /// <summary>Close every viewer (history purged or extension turned off), so no copies stay in memory.</summary>
        public static void CloseAll()
        {
            foreach (var v in Open.ToArray()) { try { v.Close(); } catch { } }
            Open.Clear();
        }

        private ValueViewer(HistoryTab tab, int column, string value)
        {
            _raw = value ?? "";
            var kind = tab.Kinds[column];
            var name = string.IsNullOrEmpty(tab.Columns[column]) ? "(No column name)" : tab.Columns[column];
            var type = tab.ColumnTypes[column];

            Title = $"{name} - {tab.Label} - Results History";
            Width = 900; Height = 600; MinWidth = 300; MinHeight = 200;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current?.MainWindow; } catch { }
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            var root = new DockPanel { Margin = new Thickness(8) };

            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Right);
            var copy = MakeButton("Copy");
            copy.ToolTip = "Copy the full value (as it came from SSMS)";
            copy.Click += (s, e) => HistoryControl.CopyText(_raw);
            var wrap = MakeButton("Wrap: On");
            buttons.Children.Add(copy);
            buttons.Children.Add(wrap);
            bar.Children.Add(buttons);

            string size = kind == ColumnKind.Binary && CellFormat.IsHex(_raw) ? $"{CellFormat.ByteCount(_raw):N0} bytes" : $"{_raw.Length:N0} characters";
            string note = kind != ColumnKind.Xml && _raw.Length >= Limits.SsmsNonXmlCharLimit
                ? "  ·  May have been cut by SSMS (Tools > Options > Query Results > SQL Server > Results to Grid > Maximum characters retrieved)."
                : "";
            bar.Children.Add(new TextBlock
            {
                Text = $"{name}  ·  {(string.IsNullOrEmpty(type) ? "unknown type" : type)}  ·  {size}  ·  {tab.Label}{note}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);

            _text = new TextBox
            {
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = "Formatting…",
            };
            _text.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            _text.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            _text.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            _text.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.CaretBrushProperty, EnvironmentColors.ToolWindowTextBrushKey);
            _text.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.SelectionBrushProperty, EnvironmentColors.SystemHighlightBrushKey);
            root.Children.Add(_text);

            wrap.Click += (s, e) =>
            {
                bool on = _text.TextWrapping != TextWrapping.Wrap;
                _text.TextWrapping = on ? TextWrapping.Wrap : TextWrapping.NoWrap;
                wrap.Content = on ? "Wrap: On" : "Wrap: Off";
            };

            Content = root;
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

            // Indenting a large XML value can take a moment: do it off the UI thread.
            var raw = _raw;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string shown;
                try { shown = await Task.Run(() => CellFormat.ForViewer(kind, raw)); }
                catch { shown = raw; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try { if (IsLoaded || IsVisible) _text.Text = shown; } catch (Exception ex) { Log.Error("ValueViewer text", ex); }
            }).FileAndForget("ResultsHistory/ValueViewer");
        }

        private static Button MakeButton(string text)
        {
            var b = new Button { Content = text, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2), MinWidth = 70 };
            b.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            return b;
        }
    }
}
