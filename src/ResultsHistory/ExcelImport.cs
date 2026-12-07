using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Sylvan.Data.Excel;

namespace ResultsHistory
{
    /// <summary>
    /// Reads an Excel workbook (held in memory) into one SQL Server temp table per sheet. Ported from DaffyDB's
    /// ExcelWorkbook (same Sylvan.Data.Excel 0.5.8, same rules), with SQL Server types instead of DuckDB's:
    ///
    /// Each sheet is read twice. The first pass (Survey) looks at every cell to type each column, so nothing is
    /// guessed from a sample. The second pass (SheetReader) streams the rows to SqlBulkCopy as the survey typed them.
    ///
    /// A sheet is a table when its first non-empty row is a header (all text) with nothing to the right of it
    /// further down. A first row that is not all text is data, and the columns are named column_A, column_B, ...
    /// Anything else (a title above the table, a report laid out around it) is skipped and said so.
    /// </summary>
    internal static class ExcelImport
    {
        public enum Kind { Empty, Integer, Double, Decimal, Date, Timestamp, Time, Boolean, Text }   // Decimal: CSV only

        public sealed class Column
        {
            // Properties (not fields): the import dialog binds to them.
            public int Ordinal { get; set; }            // Excel column index (0 = A)
            public string Name { get; set; }
            public Kind Kind { get; set; }
            public int MaxTextLength { get; set; }      // longest value written as text (Text columns)
            public bool FitsInt { get; set; } = true;   // every Integer value fits in int
            public int IntDigits { get; set; }          // Decimal: most digits before the point
            public int Scale { get; set; }              // Decimal: most digits after the point
            public string Letter => ExcelImport.Letter(Ordinal);
            // Parquet: the file's schema decides the type, so the column carries it rather than a Kind.
            public string SqlTypeOverride { get; set; }
            public Type ClrType { get; set; }
            public string Source { get; set; }          // what the file says about the column (Parquet type, partition folder)
            public string SourceText => Source ?? Letter;
            public string SqlType
            {
                get
                {
                    if (SqlTypeOverride != null) return SqlTypeOverride;
                    switch (Kind)
                    {
                        case Kind.Integer: return FitsInt ? "int" : "bigint";
                        case Kind.Double: return "float";
                        case Kind.Decimal: return $"decimal({Math.Max(1, IntDigits + Scale)},{Scale})";
                        case Kind.Date: return "date";
                        case Kind.Timestamp: return "datetime2(3)";
                        case Kind.Time: return "time(3)";
                        case Kind.Boolean: return "bit";
                        case Kind.Empty: return "nvarchar(255)";
                        default: return MaxTextLength > 4000 ? "nvarchar(max)" : $"nvarchar({Math.Max(1, MaxTextLength)})";
                    }
                }
            }
        }

        /// <summary>What the survey found in one sheet.</summary>
        public sealed class SheetInfo
        {
            public string Sheet;
            public string NameHint;                     // base for the default temp name (CSV: file name without extension)
            public int HeaderRow;                       // 0 = no header row
            public List<Column> Columns = new List<Column>();
            public long Rows;
            public string Problem;                      // null = loadable
            public string Note;                         // shown with "Ready" (e.g. Parquet columns left out)
            public object Tag;                          // Parquet: the files and column mapping for the second pass
            public bool Loadable => Problem == null;
        }

        public static ExcelWorkbookType WorkbookType(string path)
        {
            switch (Path.GetExtension(path)?.ToLowerInvariant())
            {
                case ".xlsx": case ".xlsm": case ".xltx": case ".xltm": return ExcelWorkbookType.ExcelXml;
                case ".xlsb": return ExcelWorkbookType.ExcelBinary;
                case ".xls": return ExcelWorkbookType.Excel;
                default: return ExcelWorkbookType.Unknown;
            }
        }

        private static ExcelDataReaderOptions ReaderOptions() => new ExcelDataReaderOptions
        {
            Schema = ExcelSchema.NoHeaders,   // the first row is judged, not assumed to be a header
            ReadHiddenRows = true,            // rows hidden by a filter are still data
            ReadHiddenWorksheets = false,     // a hidden sheet is left out
        };

        public static ExcelDataReader Open(byte[] file, ExcelWorkbookType type) =>
            ExcelDataReader.Create(new MemoryStream(file, writable: false), type, ReaderOptions());

        /// <summary>First pass over every visible sheet.</summary>
        public static List<SheetInfo> Survey(byte[] file, ExcelWorkbookType type, CancellationToken ct)
        {
            var result = new List<SheetInfo>();
            using (var reader = Open(file, type))
            {
                foreach (var sheet in reader.WorksheetNames.ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    var info = new SheetInfo { Sheet = sheet };
                    try
                    {
                        if (!reader.TryOpenWorksheet(sheet)) info.Problem = "The sheet could not be opened.";
                        else SurveySheet(reader, info, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { info.Problem = "Could not be read: " + FirstLine(ex.Message); info.Columns.Clear(); }
                    result.Add(info);
                }
            }
            return result;
        }

        private static void SurveySheet(ExcelDataReader reader, SheetInfo info, CancellationToken ct)
        {
            string[] headers = new string[0];
            var kinds = new List<Kind>();
            var maxLen = new List<int>();
            var fitsInt = new List<bool>();
            int widest = -1;
            bool first = true;
            long rows = 0;

            while (reader.Read())
            {
                if ((rows & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                if (IsBlank(reader)) continue;

                // The first row with anything in it: a header when every value in it is text.
                if (first)
                {
                    first = false;
                    bool allText = true;
                    for (int i = 0; i < reader.RowFieldCount && allText; i++)
                    {
                        var k = CellKind(reader, i);
                        allText = k == Kind.Empty || k == Kind.Text;
                    }
                    if (allText)
                    {
                        info.HeaderRow = reader.RowNumber;
                        headers = new string[reader.RowFieldCount];
                        for (int i = 0; i < headers.Length; i++)
                            headers[i] = CellKind(reader, i) == Kind.Empty ? null : HeaderText(reader.GetString(i));
                        continue;
                    }
                }

                rows++;
                for (int i = 0; i < reader.RowFieldCount; i++)
                {
                    var kind = CellKind(reader, i);
                    if (kind == Kind.Empty) continue;
                    while (kinds.Count <= i) { kinds.Add(Kind.Empty); maxLen.Add(0); fitsInt.Add(true); }
                    kinds[i] = Merge(kinds[i], kind);
                    maxLen[i] = Math.Max(maxLen[i], Text(reader, i, kind).Length);
                    if (kind == Kind.Integer) { double v = reader.GetDouble(i); if (v < int.MinValue || v > int.MaxValue) fitsInt[i] = false; }
                    widest = Math.Max(widest, i);
                }
            }

            info.Rows = rows;
            if (info.HeaderRow == 0 && widest < 0) { info.Problem = "Empty sheet."; return; }

            // A title above the table, or notes beside it, put values past the header's last column.
            int headerWidth = Array.FindLastIndex(headers, h => h != null) + 1;
            if (info.HeaderRow != 0 && widest >= headerWidth)
            {
                info.Problem = $"Not laid out as a table: values in column {Letter(widest)}, right of the header row (row {info.HeaderRow}).";
                return;
            }

            int width = info.HeaderRow != 0 ? headerWidth : widest + 1;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < width; i++)
            {
                string header = i < headers.Length ? headers[i] : null;
                var kind = i < kinds.Count ? kinds[i] : Kind.Empty;
                if (header == null && kind == Kind.Empty) continue;   // space beside a table that doesn't start in column A

                string name = header ?? "column_" + Letter(i);
                if (name.Length > 128) name = name.Substring(0, 128);
                while (!names.Add(name)) name = Truncate(name, 128 - 8 - Letter(i).Length) + "_column_" + Letter(i);
                info.Columns.Add(new Column
                {
                    Ordinal = i, Name = name, Kind = kind,
                    MaxTextLength = i < maxLen.Count ? maxLen[i] : 0,
                    FitsInt = i >= fitsInt.Count || fitsInt[i],
                });
            }
            if (info.Columns.Count == 0) info.Problem = "No columns found.";
        }

        /// <summary>
        /// What one cell holds. Excel keeps dates and times as numbers and only the cell's format says which is
        /// which, so the format decides. An error such as #N/A counts as empty, and so does whitespace-only text.
        /// </summary>
        private static Kind CellKind(ExcelDataReader reader, int i)
        {
            switch (reader.GetExcelDataType(i))
            {
                case ExcelDataType.String:
                    return string.IsNullOrWhiteSpace(reader.GetString(i)) ? Kind.Empty : Kind.Text;
                case ExcelDataType.Boolean:
                    return Kind.Boolean;
                case ExcelDataType.DateTime:
                    return DateTimeOf(reader, i).TimeOfDay == TimeSpan.Zero ? Kind.Date : Kind.Timestamp;
                case ExcelDataType.Numeric:
                    double value = reader.GetDouble(i);
                    var fk = reader.GetFormat(i)?.Kind;
                    if (fk == FormatKind.Date)
                        return DateTimeOf(reader, i).TimeOfDay == TimeSpan.Zero ? Kind.Date : Kind.Timestamp;
                    // A time of day is a fraction of one; past that it is a duration such as [h]:mm: a number.
                    if (fk == FormatKind.Time && value >= 0 && value < 1) return Kind.Time;
                    return value == Math.Floor(value) && Math.Abs(value) <= MaxExactInteger ? Kind.Integer : Kind.Double;
                default:
                    return Kind.Empty;
            }
        }

        /// <summary>Beyond 2^53 a double no longer holds every integer.</summary>
        private const double MaxExactInteger = 9007199254740992;

        /// <summary>Whole + fractional = fractional; date + timestamp = timestamp; any other mix = text.</summary>
        private static Kind Merge(Kind column, Kind cell)
        {
            if (column == cell || cell == Kind.Empty) return column;
            if (column == Kind.Empty) return cell;
            if ((column == Kind.Integer && cell == Kind.Double) || (column == Kind.Double && cell == Kind.Integer)) return Kind.Double;
            if ((column == Kind.Date && cell == Kind.Timestamp) || (column == Kind.Timestamp && cell == Kind.Date)) return Kind.Timestamp;
            return Kind.Text;
        }

        /// <summary>A value in a text column, written the way it reads rather than how it is stored.</summary>
        private static string Text(ExcelDataReader reader, int i, Kind cell)
        {
            switch (cell)
            {
                case Kind.Integer:
                case Kind.Double:
                    return reader.GetDouble(i).ToString("R", CultureInfo.InvariantCulture);
                case Kind.Date:
                case Kind.Timestamp:
                    var value = DateTimeOf(reader, i);
                    string format = cell == Kind.Date ? "yyyy-MM-dd" : value.Millisecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fff";
                    return value.ToString(format, CultureInfo.InvariantCulture);
                case Kind.Time:
                    return TimeOf(reader, i).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
                case Kind.Boolean:
                    return reader.GetBoolean(i) ? "TRUE" : "FALSE";
                default:
                    return reader.GetString(i);
            }
        }

        /// <summary>A header as a column name: each run of whitespace (Alt+Enter line breaks too) becomes one space.</summary>
        public static string HeaderText(string text) => string.Join(" ", (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        /// <summary>A date cell, to the millisecond (13:30 can come back as 13:29:59.9999999).</summary>
        private static DateTime DateTimeOf(ExcelDataReader reader, int i)
        {
            long ticks = reader.GetDateTime(i).Ticks;
            return new DateTime((ticks + TimeSpan.TicksPerMillisecond / 2) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond);
        }

        private static TimeSpan TimeOf(ExcelDataReader reader, int i) =>
            TimeSpan.FromTicks(Math.Min((long)Math.Round(reader.GetDouble(i) * 86400000) * TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerDay - TimeSpan.TicksPerMillisecond));

        private static bool IsBlank(ExcelDataReader reader)
        {
            for (int i = 0; i < reader.RowFieldCount; i++)
                if (CellKind(reader, i) != Kind.Empty) return false;
            return true;
        }

        /// <summary>A column's letter as Excel shows it: 0 is A, 25 is Z, 26 is AA.</summary>
        public static string Letter(int ordinal)
        {
            string letters = "";
            for (int n = ordinal + 1; n > 0; n = (n - 1) / 26) letters = (char)('A' + (n - 1) % 26) + letters;
            return letters;
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, Math.Max(0, max));

        public static string FirstLine(string text)
        {
            int nl = (text ?? "").IndexOfAny(new[] { '\r', '\n' });
            return nl < 0 ? text : text.Substring(0, nl).TrimEnd();
        }

        // ------------------------------------------------------------------ temp table names and SQL

        /// <summary>Default temp table name for a sheet: "#" + letters, digits and underscores.</summary>
        public static string DefaultTempName(string sheet)
        {
            var sb = new StringBuilder("#");
            bool underscore = false;
            foreach (char c in sheet ?? "")
            {
                if (char.IsLetterOrDigit(c)) { sb.Append(c); underscore = false; }
                else if (!underscore && sb.Length > 1) { sb.Append('_'); underscore = true; }
            }
            var name = sb.ToString().TrimEnd('_');
            if (name.Length <= 1) name = "#Sheet";
            return name.Length > 100 ? name.Substring(0, 100) : name;
        }

        /// <summary>Null when the name is a valid LOCAL temp table name; otherwise why not.</summary>
        public static string ValidateTempName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Enter a temp table name.";
            if (name != name.Trim()) return "Remove the spaces at the start or end.";
            if (!name.StartsWith("#")) return "Temp table names must start with #. Only temp tables can be created.";
            if (name.StartsWith("##")) return "Global temp tables (##) are visible to other sessions; use a single #.";
            if (name.Length < 2) return "Add a name after the #.";
            if (name.Length > 116) return "Temp table names can be at most 116 characters.";
            if (name.Any(char.IsControl)) return "The name contains a control character.";
            return null;
        }

        /// <summary>[name] with ] doubled: safe for any name, and [#x] is still a temp table.</summary>
        public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

        public static string Literal(string s) => "N'" + s.Replace("'", "''") + "'";

        public static string CreateTableSql(string tempName, IEnumerable<Column> columns) =>
            "CREATE TABLE " + Quote(tempName) + " (" + string.Join(", ", columns.Select(c => Quote(c.Name) + " " + c.SqlType + " NULL")) + ");";

        // ------------------------------------------------------------------ second pass: rows for SqlBulkCopy

        /// <summary>One sheet's rows (after the header), typed as the survey decided.</summary>
        public sealed class SheetReader : ImportRows
        {
            private readonly ExcelDataReader _r;

            public SheetReader(ExcelDataReader reader, SheetInfo info, CancellationToken ct) : base(info, ct)
            {
                _r = reader;
                if (!_r.TryOpenWorksheet(info.Sheet)) throw new InvalidDataException("The sheet could not be opened again.");
            }

            protected override void Dispose(bool disposing) { if (disposing) _r.Dispose(); base.Dispose(disposing); }

            protected override bool ReadRow(object[] values)
            {
                while (_r.Read())
                {
                    Ct.ThrowIfCancellationRequested();
                    if (_r.RowNumber == Info.HeaderRow || IsBlank(_r)) continue;
                    for (int c = 0; c < Info.Columns.Count; c++) values[c] = Value(Info.Columns[c]);
                    return true;
                }
                return false;
            }

            private object Value(Column col)
            {
                int i = col.Ordinal;
                var cell = i < _r.RowFieldCount ? CellKind(_r, i) : Kind.Empty;
                if (cell == Kind.Empty) return DBNull.Value;
                switch (col.Kind)
                {
                    case Kind.Integer: return col.FitsInt ? (object)(int)_r.GetDouble(i) : (long)_r.GetDouble(i);
                    case Kind.Double: return _r.GetDouble(i);
                    case Kind.Date: return DateTimeOf(_r, i).Date;
                    case Kind.Timestamp: return DateTimeOf(_r, i);
                    case Kind.Time: return TimeOf(_r, i);
                    case Kind.Boolean: return _r.GetBoolean(i);
                    default: return Text(_r, i, cell);
                }
            }
        }
    }

    /// <summary>
    /// Rows of one sheet or CSV file for SqlBulkCopy, which maps by ordinal (reader column n = table column n).
    /// Counts rows for progress; cancelling makes Read throw, which aborts the copy.
    /// </summary>
    internal abstract class ImportRows : DbDataReader
    {
        protected readonly ExcelImport.SheetInfo Info;
        protected readonly CancellationToken Ct;
        private readonly object[] _values;
        private long _rows;

        public long RowsRead => Interlocked.Read(ref _rows);

        protected ImportRows(ExcelImport.SheetInfo info, CancellationToken ct)
        {
            Info = info; Ct = ct;
            _values = new object[info.Columns.Count];
        }

        /// <summary>Fill <paramref name="values"/> with the next data row (DBNull for empty); false at the end.</summary>
        protected abstract bool ReadRow(object[] values);

        public override bool Read()
        {
            if (!ReadRow(_values)) return false;
            Interlocked.Increment(ref _rows);
            return true;
        }

        public override int FieldCount => _values.Length;
        public override object GetValue(int ordinal) => _values[ordinal];
        public override bool IsDBNull(int ordinal) => _values[ordinal] is DBNull;
        public override string GetName(int ordinal) => Info.Columns[ordinal].Name;
        public override int GetOrdinal(string name) => Info.Columns.FindIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        public override Type GetFieldType(int ordinal)
        {
            var c = Info.Columns[ordinal];
            if (c.ClrType != null) return c.ClrType;
            switch (c.Kind)
            {
                case ExcelImport.Kind.Integer: return c.FitsInt ? typeof(int) : typeof(long);
                case ExcelImport.Kind.Double: return typeof(double);
                case ExcelImport.Kind.Decimal: return typeof(decimal);
                case ExcelImport.Kind.Date: case ExcelImport.Kind.Timestamp: return typeof(DateTime);
                case ExcelImport.Kind.Time: return typeof(TimeSpan);
                case ExcelImport.Kind.Boolean: return typeof(bool);
                default: return typeof(string);
            }
        }
        public override string GetDataTypeName(int ordinal) => Info.Columns[ordinal].SqlType;
        public override int GetValues(object[] values) { int n = Math.Min(values.Length, _values.Length); Array.Copy(_values, values, n); return n; }
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));
        public override bool GetBoolean(int ordinal) => (bool)_values[ordinal];
        public override byte GetByte(int ordinal) => Convert.ToByte(_values[ordinal]);
        public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
        {
            if (!(_values[ordinal] is byte[] bytes)) throw new InvalidCastException("Not a binary value.");
            if (buffer == null) return bytes.Length;
            int n = (int)Math.Max(0, Math.Min(length, bytes.Length - dataOffset));
            if (n > 0) Array.Copy(bytes, dataOffset, buffer, bufferOffset, n);
            return n;
        }
        public override char GetChar(int ordinal) => Convert.ToChar(_values[ordinal]);
        public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => (DateTime)_values[ordinal];
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(_values[ordinal]);
        public override double GetDouble(int ordinal) => Convert.ToDouble(_values[ordinal]);
        public override float GetFloat(int ordinal) => Convert.ToSingle(_values[ordinal]);
        public override Guid GetGuid(int ordinal) => (Guid)_values[ordinal];
        public override short GetInt16(int ordinal) => Convert.ToInt16(_values[ordinal]);
        public override int GetInt32(int ordinal) => Convert.ToInt32(_values[ordinal]);
        public override long GetInt64(int ordinal) => Convert.ToInt64(_values[ordinal]);
        public override string GetString(int ordinal) => Convert.ToString(_values[ordinal], CultureInfo.InvariantCulture);
        public override bool HasRows => Info.Rows > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override bool NextResult() => false;
        public override System.Collections.IEnumerator GetEnumerator() => new DbEnumerator(this);
    }
}