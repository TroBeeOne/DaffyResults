using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>
    /// Magnifying-glass search at the right end of the tab row. Searches the FULL values of the selected tab only.
    /// Enter / F3 = next, Shift+Enter / Shift+F3 = previous, Esc = close. Options: match case, whole cell,
    /// one column or all, and "show only matching rows" (a view filter; the stored rows are never changed).
    /// </summary>
    internal sealed class SearchBar : StackPanel
    {
        private readonly Func<(HistoryTab tab, DataGrid grid)> _current;
        private readonly ToggleButton _icon;
        private readonly StackPanel _expanded;
        private readonly TextBox _box;
        private readonly TextBlock _count;
        private readonly Button _options;
        private readonly DispatcherTimer _debounce;

        private bool _matchCase, _wholeCell, _filterRows;
        private int _column = -1;                       // -1 = all columns
        private readonly List<(string[] row, int col)> _matches = new List<(string[], int)>();
        private int _index = -1;
        private DataGrid _searchedGrid;

        public SearchBar(Func<(HistoryTab, DataGrid)> current)
        {
            _current = current;
            Orientation = Orientation.Horizontal;

            _expanded = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
            _box = new TextBox { Width = 180, Margin = new Thickness(0, 0, 4, 0), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Search this result. Enter / F3: next, Shift+Enter / Shift+F3: previous, Esc: close" };
            _box.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ComboBoxBackgroundBrushKey);
            _box.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ComboBoxTextBrushKey);
            _box.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ComboBoxBorderBrushKey);
            _box.SetResourceReference(TextBoxBase.CaretBrushProperty, EnvironmentColors.ComboBoxTextBrushKey);
            _box.TextChanged += (s, e) => { _debounce.Stop(); _debounce.Start(); };
            _box.PreviewKeyDown += (s, e) => Guard(() => OnBoxKey(e));

            _options = Flat(Icons.Settings, "Search options");
            _options.Click += (s, e) => Guard(ShowOptions);
            _count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0), MinWidth = 60 };
            var prev = Flat(Icons.Up, "Previous match (Shift+Enter, Shift+F3)");
            prev.Click += (s, e) => Guard(() => Step(-1));
            var next = Flat(Icons.Down, "Next match (Enter, F3)");
            next.Click += (s, e) => Guard(() => Step(+1));
            var close = Flat(Icons.Close, "Close search (Esc)");
            close.Click += (s, e) => Guard(Close);


            _expanded.Children.Add(_box);
            _expanded.Children.Add(_options);
            _expanded.Children.Add(_count);
            _expanded.Children.Add(prev);
            _expanded.Children.Add(next);
            _expanded.Children.Add(close);

            _icon = new ToggleButton { Content = Glyph(Icons.Search), ToolTip = "Search this result", Focusable = false, Padding = new Thickness(4, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center };
            StyleFlat(_icon);
            _icon.Click += (s, e) => Guard(() => { if (_icon.IsChecked == true) Open(); else Close(); });

            Children.Add(_expanded);
            Children.Add(_icon);

            // Names for screen readers (and UI Automation tests).
            System.Windows.Automation.AutomationProperties.SetName(_icon, "Search this result");
            System.Windows.Automation.AutomationProperties.SetName(_box, "Search text");
            System.Windows.Automation.AutomationProperties.SetAutomationId(_count, "SearchMatches");   // its Name is the count text
            System.Windows.Automation.AutomationProperties.SetName(_options, "Search options");
            System.Windows.Automation.AutomationProperties.SetName(prev, "Previous match");
            System.Windows.Automation.AutomationProperties.SetName(next, "Next match");
            System.Windows.Automation.AutomationProperties.SetName(close, "Close search");

            _debounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _debounce.Tick += (s, e) => { _debounce.Stop(); Guard(() => Run(selectFirst: true)); };
        }

        public bool IsOpen => _expanded.Visibility == Visibility.Visible;

        /// <summary>Test hook: "term[|option...]" where options are case, whole, filter, col=N, next, prev, close. Returns the count text.</summary>
        internal string TestRun(string spec)
        {
            var parts = (spec ?? "").Split('|');
            if (!IsOpen) Open();
            foreach (var o in parts.Skip(1))
            {
                if (o == "case") _matchCase = true;
                else if (o == "whole") _wholeCell = true;
                else if (o == "filter") _filterRows = true;
                else if (o.StartsWith("col=")) _column = int.Parse(o.Substring(4));
            }
            _debounce.Stop();
            _box.Text = parts[0];
            _debounce.Stop();
            Run(selectFirst: true);
            foreach (var o in parts.Skip(1)) { if (o == "next") Step(+1); else if (o == "prev") Step(-1); }
            var (_, grid) = _current();
            var result = $"{_count.Text} | grid rows shown={grid?.Items.Count}";
            if (parts.Contains("close")) { Close(); result += $" | after close rows shown={grid?.Items.Count}"; }
            _matchCase = _wholeCell = _filterRows = false; _column = -1;
            return result;
        }

        private static void Guard(Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error("Search", ex); }
        }

        // ------------------------------------------------------------------ open / close

        public void Open()
        {
            _expanded.Visibility = Visibility.Visible;
            _icon.IsChecked = true;
            _box.Focus();
            _box.SelectAll();
            if (_box.Text.Length > 0) Run(selectFirst: true);
        }

        public void Close()
        {
            _debounce.Stop();
            _expanded.Visibility = Visibility.Collapsed;
            _icon.IsChecked = false;
            ClearFilter(_searchedGrid);
            _searchedGrid = null;
            _matches.Clear(); _index = -1; _count.Text = "";
        }

        /// <summary>Called by the window: F3 / Shift+F3 anywhere in Results History, Esc while searching.</summary>
        public bool HandleKey(KeyEventArgs e)
        {
            if (e.Key == Key.F3)
            {
                if (!IsOpen) { Open(); return true; }
                if (_index < 0 && _box.Text.Length > 0) Run(selectFirst: false);
                Step((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1);
                return true;
            }
            return false;
        }

        /// <summary>The selected tab changed or its grid was rebuilt (rows still loading): search it again.</summary>
        public void Reapply()
        {
            if (!IsOpen) return;
            var (_, grid) = _current();
            if (!ReferenceEquals(grid, _searchedGrid)) { ClearFilter(_searchedGrid); _column = ColumnStillValid(); }
            Run(selectFirst: false);
        }

        private int ColumnStillValid()
        {
            var (tab, _) = _current();
            return tab != null && _column < tab.Columns.Length ? _column : -1;
        }

        private void OnBoxKey(KeyEventArgs e)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            switch (e.Key)
            {
                case Key.Enter:
                    if (_debounce.IsEnabled) { _debounce.Stop(); Run(selectFirst: true); }
                    else Step(shift ? -1 : +1);
                    e.Handled = true; break;
                case Key.F3:
                    if (_debounce.IsEnabled) { _debounce.Stop(); Run(selectFirst: true); }
                    else Step(shift ? -1 : +1);
                    e.Handled = true; break;
                case Key.Escape:
                    Close(); e.Handled = true; break;
            }
        }

        // ------------------------------------------------------------------ search

        private bool Matches(string v, string term, StringComparison cmp) =>
            v != null && (_wholeCell ? string.Equals(v, term, cmp) : v.IndexOf(term, cmp) >= 0);

        private bool RowMatches(string[] r, string term, StringComparison cmp)
        {
            if (_column >= 0) return _column < r.Length && Matches(r[_column], term, cmp);
            for (int c = 0; c < r.Length; c++) if (Matches(r[c], term, cmp)) return true;
            return false;
        }

        private void Run(bool selectFirst)
        {
            var (tab, grid) = _current();
            _matches.Clear(); _index = -1;
            if (tab == null || grid == null) { _count.Text = ""; return; }
            _searchedGrid = grid;
            var term = _box.Text;
            var view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
            if (term.Length == 0) { ClearFilter(grid); _count.Text = ""; return; }

            var cmp = _matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (view != null)
            {
                if (_filterRows) view.Filter = o => o is string[] r && RowMatches(r, term, cmp);
                else if (view.Filter != null) view.Filter = null;
            }
            // Matches in the order the grid shows them (respects sorting and the filter).
            foreach (var item in grid.Items)
            {
                if (!(item is string[] r)) continue;
                if (_column >= 0) { if (_column < r.Length && Matches(r[_column], term, cmp)) _matches.Add((r, _column)); }
                else for (int c = 0; c < r.Length; c++) if (Matches(r[c], term, cmp)) _matches.Add((r, c));
            }
            if (_matches.Count == 0) { _count.Text = "No matches"; return; }
            if (selectFirst) Step(+1);
            else _count.Text = $"{_matches.Count:N0} matches";
        }

        private void Step(int dir)
        {
            if (_matches.Count == 0) return;
            _index = _index < 0 ? (dir > 0 ? 0 : _matches.Count - 1) : (_index + dir + _matches.Count) % _matches.Count;
            _count.Text = $"{_index + 1:N0} of {_matches.Count:N0}";
            var (row, col) = _matches[_index];
            var grid = _searchedGrid;
            if (grid == null || col >= grid.Columns.Count) return;
            var cell = new DataGridCellInfo(row, grid.Columns[col]);
            grid.SelectedCells.Clear();
            grid.CurrentCell = cell;
            grid.SelectedCells.Add(cell);
            grid.ScrollIntoView(row, grid.Columns[col]);
        }

        private static void ClearFilter(DataGrid grid)
        {
            if (grid?.ItemsSource == null) return;
            var view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
            if (view?.Filter != null) view.Filter = null;
        }

        // ------------------------------------------------------------------ options menu

        private void ShowOptions()
        {
            var (tab, _) = _current();
            var menu = new ContextMenu { PlacementTarget = _options, Placement = PlacementMode.Bottom };
            menu.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
            menu.Items.Add(Check("Match case", _matchCase, v => _matchCase = v));
            menu.Items.Add(Check("Whole cell only", _wholeCell, v => _wholeCell = v));
            menu.Items.Add(Check("Show only matching rows", _filterRows, v => _filterRows = v));
            menu.Items.Add(new Separator());
            var cols = new MenuItem { Header = "Search in" };
            cols.Items.Add(Radio("All columns", _column == -1, () => _column = -1));
            if (tab != null)
                for (int c = 0; c < tab.Columns.Length; c++)
                {
                    int ci = c;
                    var name = string.IsNullOrEmpty(tab.Columns[c]) ? $"(No column name) #{c + 1}" : tab.Columns[c];
                    cols.Items.Add(Radio(name, _column == c, () => _column = ci));
                }
            menu.Items.Add(cols);
            menu.Closed += (s, e) => _box.Focus();
            menu.IsOpen = true;
        }

        private MenuItem Check(string header, bool value, Action<bool> set)
        {
            var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = value, StaysOpenOnClick = true };
            mi.Click += (s, e) => Guard(() => { set(mi.IsChecked); Run(selectFirst: true); });
            return mi;
        }

        private MenuItem Radio(string header, bool value, Action select)
        {
            var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = value };
            mi.Click += (s, e) => Guard(() => { select(); Run(selectFirst: true); });
            return mi;
        }

        // ------------------------------------------------------------------ look

        /// <summary>Segoe Fluent Icons / MDL2 code points (built from numbers so the source file stays ASCII).</summary>
        private static class Icons
        {
            public static readonly string Search = char.ConvertFromUtf32(0xE721);
            public static readonly string Settings = char.ConvertFromUtf32(0xE713);
            public static readonly string Up = char.ConvertFromUtf32(0xE70E);
            public static readonly string Down = char.ConvertFromUtf32(0xE70D);
            public static readonly string Close = char.ConvertFromUtf32(0xE711);
        }

        private static TextBlock Glyph(string g) =>
            new TextBlock { Text = g, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        private static Button Flat(string glyph, string tip)
        {
            var b = new Button { Content = Glyph(glyph), ToolTip = tip, Focusable = false, Padding = new Thickness(4, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center };
            StyleFlat(b);
            return b;
        }

        private static void StyleFlat(ButtonBase b)
        {
            b.SetResourceReference(StyleProperty, "SearchFlat");
        }
    }
}
