using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Sylvan.Data.Csv;

namespace ResultsHistory
{
    /// <summary>
    /// A CSV (or tab-separated) file, held in memory, as one temp table. Same approach as ExcelImport: the first
    /// pass reads every value to type each column, the second streams the rows to SqlBulkCopy.
    ///
    /// CSV has no types, so each value is classified from its text, conservatively: numbers in invariant format
    /// (no thousands separators; leading zeros such as "00123" stay text, so ZIP codes and ids keep them),
    /// true/false, and ISO dates (yyyy-MM-dd[ HH:mm:ss[.fff]]) or dates in this PC's short date format.
    /// A column whose values mix kinds is text. The first non-blank row is a header when every value in it is text.
    /// </summary>
    internal static class CsvImport
    {
        public static bool IsCsv(string path)
        {
            switch (Path.GetExtension(path)?.ToLowerInvariant())
            {
                case ".csv": case ".tsv": case ".tab": case ".txt": return true;
                default: return false;
            }
        }

        private static CsvDataReader Open(byte[] file, string path)
        {
            var ext = Path.GetExtension(path)?.ToLowerInvariant();
            var options = new CsvDataReaderOptions
            {
                HasHeaders = false,                       // judged below, like a sheet's first row
                MaxBufferSize = 64 * 1024 * 1024,         // allow long values (characters)
            };
            if (ext == ".tsv" || ext == ".tab") options.Delimiter = '\t';   // otherwise Sylvan detects , ; | or tab
            var text = new StreamReader(new MemoryStream(file, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return CsvDataReader.Create(text, options);
        }

        private enum K { Empty, Integer, Decimal, Double, Date, Timestamp, Boolean, Text }

        private sealed class Acc { public K Kind; public int MaxLen, IntDigits, Scale; public bool FitsInt = true; }

        public static ExcelImport.SheetInfo Survey(byte[] file, string path, CancellationToken ct)
        {
            var info = new ExcelImport.SheetInfo { Sheet = Path.GetFileName(path), NameHint = Path.GetFileNameWithoutExtension(path) };
            try { SurveyFile(file, path, info, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { info.Problem = "Could not be read: " + ExcelImport.FirstLine(ex.Message); info.Columns.Clear(); }
            return info;
        }

        private static void SurveyFile(byte[] file, string path, ExcelImport.SheetInfo info, CancellationToken ct)
        {
            string[] headers = null;
            var acc = new List<Acc>();
            int rowIndex = 0;
            bool first = true;
            long rows = 0;
            using (var r = Open(file, path))
            {
                while (r.Read())
                {
                    rowIndex++;
                    if ((rowIndex & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    int n = r.RowFieldCount;
                    if (IsBlank(r, n)) continue;

                    if (first)
                    {
                        first = false;
                        bool allText = true;
                        for (int i = 0; i < n && allText; i++) { var k = Classify(r.GetString(i), out _, out _); allText = k == K.Empty || k == K.Text; }
                        if (allText)
                        {
                            info.HeaderRow = rowIndex;
                            headers = new string[n];
                            for (int i = 0; i < n; i++) { var h = ExcelImport.HeaderText(r.GetString(i)); headers[i] = h.Length == 0 ? null : h; }
                            continue;
                        }
                    }

                    rows++;
                    for (int i = 0; i < n; i++)
                    {
                        string s = r.GetString(i);
                        var k = Classify(s, out int intDigits, out int scale);
                        while (acc.Count <= i) acc.Add(new Acc());
                        if (k == K.Empty) continue;
                        var a = acc[i];
                        a.Kind = Merge(a.Kind, k);
                        a.MaxLen = Math.Max(a.MaxLen, s.Length);
                        a.IntDigits = Math.Max(a.IntDigits, intDigits);
                        a.Scale = Math.Max(a.Scale, scale);
                        if (k == K.Integer && (!int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))) a.FitsInt = false;
                    }
                }
            }

            info.Rows = rows;
            int width = Math.Max(headers?.Length ?? 0, acc.Count);
            if (width == 0) { info.Problem = "Empty file."; return; }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < width; i++)
            {
                string header = headers != null && i < headers.Length ? headers[i] : null;
                var a = i < acc.Count ? acc[i] : new Acc();
                string name = header ?? "column_" + (i + 1);
                if (name.Length > 128) name = name.Substring(0, 128);
                for (int d = 2; !names.Add(name); d++) name = (header ?? "column_" + (i + 1)) + "_" + d;
                var col = new ExcelImport.Column { Ordinal = i, Name = name, MaxTextLength = a.MaxLen, FitsInt = a.FitsInt, IntDigits = a.IntDigits, Scale = a.Scale };
                switch (a.Kind)
                {
                    case K.Integer: col.Kind = ExcelImport.Kind.Integer; break;
                    case K.Decimal: col.Kind = a.IntDigits + a.Scale <= 38 ? ExcelImport.Kind.Decimal : ExcelImport.Kind.Double; break;
                    case K.Double: col.Kind = ExcelImport.Kind.Double; break;
                    case K.Date: col.Kind = ExcelImport.Kind.Date; break;
                    case K.Timestamp: col.Kind = ExcelImport.Kind.Timestamp; break;
                    case K.Boolean: col.Kind = ExcelImport.Kind.Boolean; break;
                    case K.Empty: col.Kind = ExcelImport.Kind.Empty; break;
                    default: col.Kind = ExcelImport.Kind.Text; break;
                }
                info.Columns.Add(col);
            }
        }

        private static bool IsBlank(CsvDataReader r, int n)
        {
            for (int i = 0; i < n; i++) if (!string.IsNullOrWhiteSpace(r.GetString(i))) return false;
            return true;
        }

        private static readonly string[] IsoFormats =
        {
            "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF",
            "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy/MM/dd", "yyyy/MM/dd HH:mm:ss",
        };

        private static string[] _localFormats;
        private static string[] LocalFormats => _localFormats ?? (_localFormats = BuildLocalFormats());
        private static string[] BuildLocalFormats()
        {
            var f = CultureInfo.CurrentCulture.DateTimeFormat;
            return new[] { f.ShortDatePattern, f.ShortDatePattern + " " + f.ShortTimePattern, f.ShortDatePattern + " " + f.LongTimePattern };
        }

        private static bool TryDate(string s, out DateTime d) =>
            DateTime.TryParseExact(s, IsoFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ||
            DateTime.TryParseExact(s, LocalFormats, CultureInfo.CurrentCulture, DateTimeStyles.None, out d);

        private static K Classify(string s, out int intDigits, out int scale)
        {
            intDigits = 0; scale = 0;
            if (string.IsNullOrWhiteSpace(s)) return K.Empty;
            s = s.Trim();
            if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("false", StringComparison.OrdinalIgnoreCase)) return K.Boolean;

            string digits = s[0] == '-' || s[0] == '+' ? s.Substring(1) : s;
            bool leadingZero = digits.Length > 1 && digits[0] == '0' && char.IsDigit(digits[1]);
            if (!leadingZero && digits.Length > 0 && char.IsDigit(digits[0]) || digits.StartsWith("."))
            {
                if (!leadingZero && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                { intDigits = digits.Length; return K.Integer; }
                if (!leadingZero && decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
                {
                    int dot = digits.IndexOf('.');
                    string whole = dot < 0 ? digits : digits.Substring(0, dot);
                    intDigits = whole.TrimStart('0').Length;
                    scale = dot < 0 ? 0 : digits.Length - dot - 1;
                    return K.Decimal;
                }
                if (!leadingZero && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl) && !double.IsInfinity(dbl)) return K.Double;
            }
            if (TryDate(s, out var d)) return d.TimeOfDay == TimeSpan.Zero && s.IndexOf(':') < 0 ? K.Date : K.Timestamp;
            return K.Text;
        }

        private static K Merge(K column, K cell)
        {
            if (column == cell || cell == K.Empty) return column;
            if (column == K.Empty) return cell;
            bool num(K k) => k == K.Integer || k == K.Decimal || k == K.Double;
            if (num(column) && num(cell)) return column == K.Double || cell == K.Double ? K.Double : K.Decimal;
            if ((column == K.Date && cell == K.Timestamp) || (column == K.Timestamp && cell == K.Date)) return K.Timestamp;
            return K.Text;
        }

        public static ImportRows OpenRows(byte[] file, string path, ExcelImport.SheetInfo info, CancellationToken ct) => new CsvRows(Open(file, path), info, ct);

        private sealed class CsvRows : ImportRows
        {
            private readonly CsvDataReader _r;
            private int _rowIndex;

            public CsvRows(CsvDataReader r, ExcelImport.SheetInfo info, CancellationToken ct) : base(info, ct) { _r = r; }

            protected override bool ReadRow(object[] values)
            {
                while (_r.Read())
                {
                    _rowIndex++;
                    Ct.ThrowIfCancellationRequested();
                    int n = _r.RowFieldCount;
                    if (_rowIndex == Info.HeaderRow || IsBlank(_r, n)) continue;
                    for (int c = 0; c < Info.Columns.Count; c++)
                    {
                        var col = Info.Columns[c];
                        string s = col.Ordinal < n ? _r.GetString(col.Ordinal) : null;
                        values[c] = Value(col, s);
                    }
                    return true;
                }
                return false;
            }

            private static object Value(ExcelImport.Column col, string s)
            {
                if (string.IsNullOrWhiteSpace(s)) return DBNull.Value;
                var t = s.Trim();
                var inv = CultureInfo.InvariantCulture;
                switch (col.Kind)
                {
                    case ExcelImport.Kind.Integer: return col.FitsInt ? (object)int.Parse(t, NumberStyles.AllowLeadingSign, inv) : long.Parse(t, NumberStyles.AllowLeadingSign, inv);
                    case ExcelImport.Kind.Decimal: return decimal.Parse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, inv);
                    case ExcelImport.Kind.Double: return double.Parse(t, NumberStyles.Float, inv);
                    case ExcelImport.Kind.Date: TryDate(t, out var d); return d.Date;
                    case ExcelImport.Kind.Timestamp: TryDate(t, out var ts); return ts;
                    case ExcelImport.Kind.Boolean: return t.Equals("true", StringComparison.OrdinalIgnoreCase);
                    default: return s;
                }
            }

            protected override void Dispose(bool disposing) { if (disposing) _r.Dispose(); base.Dispose(disposing); }
        }
    }
}
