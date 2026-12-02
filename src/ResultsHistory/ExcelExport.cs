using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using Sylvan.Data.Excel;

namespace ResultsHistory
{
    /// <summary>
    /// Writes result tabs to an .xlsx file (one sheet per tab) with Sylvan.Data.Excel (MIT).
    /// Values are stored as SSMS's text; at export each column is converted by its SQL Server type:
    /// numbers as numbers, date/datetime/datetime2/smalldatetime as dates, everything else as text.
    /// A column falls back to text if any value would not convert cleanly (or would lose precision in Excel).
    /// Runs on a background thread over a snapshot of the rows.
    /// </summary>
    internal static class ExcelExport
    {
        internal sealed class Sheet
        {
            public string Name;
            public string[] Columns;
            public ColumnKind[] Kinds;
            public string[] Types;
            public IReadOnlyList<string[]> Rows;
        }

        /// <summary>UI thread: copy what is needed so the export never touches live history.</summary>
        public static Sheet Snapshot(HistoryTab t) => new Sheet
        {
            Name = t.Label,
            Columns = t.Columns.Select((c, i) => string.IsNullOrEmpty(c) ? $"(No column name) {i + 1}" : c).ToArray(),
            Kinds = t.Kinds.ToArray(),
            Types = t.ColumnTypes.Select(x => (x ?? "").ToLowerInvariant()).ToArray(),
            Rows = t.Rows.ToArray(),
        };

        public static void Write(string path, IList<Sheet> sheets)
        {
            using (var w = ExcelDataWriter.Create(path, new ExcelDataWriterOptions { TruncateStrings = true }))
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in sheets)
                    using (var r = new SheetReader(s))
                        w.Write(r, UniqueSheetName(s.Name, used));
            }
        }

        private static string UniqueSheetName(string name, HashSet<string> used)
        {
            var bad = new[] { '[', ']', ':', '*', '?', '/', '\\' };
            var n = new string((name ?? "Sheet").Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim('\'');
            if (n.Length == 0) n = "Sheet";
            if (n.Length > 31) n = n.Substring(0, 31);
            var candidate = n;
            for (int i = 2; !used.Add(candidate); i++)
            {
                var suffix = $" ({i})";
                candidate = (n.Length + suffix.Length > 31 ? n.Substring(0, 31 - suffix.Length) : n) + suffix;
            }
            return candidate;
        }

        // ------------------------------------------------------------------ typing

        internal enum Target { Text, Long, Decimal, Double, Date }

        internal static Target TargetFor(string serverType)
        {
            switch (serverType)
            {
                case "tinyint": case "smallint": case "int": case "bigint": case "bit": return Target.Long;
                case "decimal": case "numeric": case "money": case "smallmoney": return Target.Decimal;
                case "float": case "real": return Target.Double;
                case "date": case "datetime": case "datetime2": case "smalldatetime": return Target.Date;
                default: return Target.Text;   // time, datetimeoffset, xml, json, binary, strings, unknown
            }
        }

        private static bool IsNull(string v) => v == null || v == "NULL";

        /// <summary>Parse one SSMS display value; false if it does not convert cleanly.</summary>
        internal static bool TryConvert(Target target, string v, out object value)
        {
            value = null;
            var inv = CultureInfo.InvariantCulture;
            switch (target)
            {
                case Target.Long:
                    if (!long.TryParse(v, NumberStyles.AllowLeadingSign, inv, out var l) || Math.Abs((double)l) > 999_999_999_999_999d) return false;
                    value = l; return true;     // Excel keeps 15 significant digits: bigger ids stay text
                case Target.Decimal:
                    if (!decimal.TryParse(v, NumberStyles.Float, inv, out var d) || SignificantDigits(v) > 15) return false;
                    value = d; return true;
                case Target.Double:
                    if (!double.TryParse(v, NumberStyles.Float, inv, out var f) || double.IsNaN(f) || double.IsInfinity(f)) return false;
                    value = f; return true;
                case Target.Date:
                    if (!DateTime.TryParse(v, inv, DateTimeStyles.None, out var dt) || dt.Year < 1900) return false;
                    value = dt; return true;     // Excel dates start in 1900
            }
            return false;
        }

        private static int SignificantDigits(string v)
        {
            int n = 0; bool started = false;
            foreach (var c in v)
            {
                if (c == 'E' || c == 'e') break;
                if (!char.IsDigit(c)) continue;
                if (c != '0') started = true;
                if (started) n++;
            }
            return n;
        }

        /// <summary>DbDataReader over a snapshot. Column types are decided once, up front.</summary>
        private sealed class SheetReader : DbDataReader
        {
            private readonly Sheet _s;
            private readonly Target[] _target;
            private int _row = -1;

            public SheetReader(Sheet s)
            {
                _s = s;
                _target = new Target[s.Columns.Length];
                for (int c = 0; c < _target.Length; c++)
                {
                    var t = TargetFor(s.Types[c]);
                    if (t != Target.Text)
                        foreach (var r in s.Rows)
                        {
                            var v = c < r.Length ? r[c] : null;
                            if (!IsNull(v) && !TryConvert(t, v, out _)) { t = Target.Text; break; }
                        }
                    _target[c] = t;
                }
            }

            private string Raw(int c) => c < _s.Rows[_row].Length ? _s.Rows[_row][c] : null;

            public override object GetValue(int ordinal)
            {
                var v = Raw(ordinal);
                var t = _target[ordinal];
                if (t == Target.Text) return v ?? "";
                if (IsNull(v)) return DBNull.Value;
                return TryConvert(t, v, out var o) ? o : (object)v;
            }

            public override bool IsDBNull(int ordinal) => _target[ordinal] != Target.Text && IsNull(Raw(ordinal));

            public override Type GetFieldType(int ordinal)
            {
                switch (_target[ordinal])
                {
                    case Target.Long: return typeof(long);
                    case Target.Decimal: return typeof(decimal);
                    case Target.Double: return typeof(double);
                    case Target.Date: return typeof(DateTime);
                    default: return typeof(string);
                }
            }

            public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
            public override string GetName(int ordinal) => _s.Columns[ordinal];
            public override int GetOrdinal(string name) => Array.IndexOf(_s.Columns, name);
            public override int FieldCount => _s.Columns.Length;
            public override bool Read() => ++_row < _s.Rows.Count;
            public override bool NextResult() => false;
            public override bool HasRows => _s.Rows.Count > 0;
            public override bool IsClosed => false;
            public override int RecordsAffected => -1;
            public override int Depth => 0;
            public override object this[int ordinal] => GetValue(ordinal);
            public override object this[string name] => GetValue(GetOrdinal(name));
            public override IEnumerator GetEnumerator() => new DbEnumerator(this);

            public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal), CultureInfo.InvariantCulture);
            public override char GetChar(int ordinal) => GetString(ordinal)[0];
            public override Guid GetGuid(int ordinal) => Guid.Parse(GetString(ordinal));
            public override int GetValues(object[] values)
            {
                int n = Math.Min(values.Length, FieldCount);
                for (int i = 0; i < n; i++) values[i] = GetValue(i);
                return n;
            }
            public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length) => throw new NotSupportedException();
            public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
            {
                var s = GetString(ordinal);
                if (buffer == null) return s.Length;
                int n = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
                s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
                return n;
            }
        }
    }
}
