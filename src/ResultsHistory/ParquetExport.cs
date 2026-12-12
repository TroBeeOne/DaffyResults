using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Parquet;
using Parquet.Data;
using Parquet.Schema;
using DataColumn = Parquet.Data.DataColumn;

namespace ResultsHistory
{
    /// <summary>
    /// One table to one Parquet file. Rows are streamed: at most one row group is held in memory. The file is written
    /// under a temporary name and renamed only when it is complete, so a cancelled or failed export leaves nothing.
    /// </summary>
    internal static class ParquetExport
    {
        internal sealed class Column
        {
            public string Name, SqlType, BaseType;
            public int Precision, Scale;
            public bool Nullable;
            public string Note;       // how it is converted, or why it is left out (null: exact)
            public bool LeftOut;
        }

        internal sealed class Table
        {
            public string Schema, Name;
            public List<Column> Columns;
            public long? Rows, Bytes;       // from metadata; null when the login can't see it
            public string Blocked;          // why it can't be exported at all
            public string FullName => ExcelImport.Quote(Schema) + "." + ExcelImport.Quote(Name);
        }

        // ------------------------------------------------------------------ what will be exported (metadata only)

        public static Table Describe(IDbConnection conn, string schema, string name)
        {
            var t = new Table { Schema = schema, Name = name, Columns = new List<Column>() };
            string id = "OBJECT_ID(" + ExcelImport.Literal(t.FullName) + ")";
            using (var cmd = Command(conn, "SELECT c.*, ISNULL(b.name, t.name) AS _base, t.name AS _type, t.is_assembly_type AS _clr FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id " +
                                           "LEFT JOIN sys.types b ON b.user_type_id = c.system_type_id AND t.is_user_defined = 1 AND t.is_assembly_type = 0 WHERE c.object_id = " + id + " ORDER BY c.column_id;"))
            using (var r = cmd.ExecuteReader())
            {
                var has = new HashSet<string>(Enumerable.Range(0, r.FieldCount).Select(r.GetName), StringComparer.OrdinalIgnoreCase);
                bool flag(string col) => has.Contains(col) && !(r[col] is DBNull) && Convert.ToInt32(r[col]) != 0;   // some columns exist only on newer servers
                while (r.Read())
                {
                    var c = new Column
                    {
                        Name = (string)r["name"], BaseType = ((string)r["_base"]).ToLowerInvariant(), SqlType = (string)r["_type"],
                        Precision = Convert.ToInt32(r["precision"]), Scale = Convert.ToInt32(r["scale"]), Nullable = flag("is_nullable"),
                    };
                    if (flag("is_hidden")) continue;      // graph internals and hidden period columns: not in SELECT * either
                    if (flag("encryption_type")) { c.BaseType = "varbinary"; c.Note = "Always Encrypted: exported still encrypted"; }
                    else
                    {
                        Classify(c, flag("_clr"));
                        if (flag("is_masked")) c.Note = (c.Note == null ? "" : c.Note + "; ") + "data masking applies: you get what your login is allowed to see";
                    }
                    t.Columns.Add(c);
                }
            }
            if (t.Columns.Count == 0) t.Blocked = "The table was not found, or your login can't see its columns.";
            else if (t.Columns.All(c => c.LeftOut)) t.Blocked = "None of its columns can be exported.";
            else if (t.Columns.FirstOrDefault(c => c.BaseType == "decimal" && c.Scale > 28) is Column d)
                t.Blocked = $"Column \"{d.Name}\" is decimal({d.Precision},{d.Scale}); at most 28 decimal places can be exported without rounding.";
            try
            {
                var rows = Scalar(conn, "SELECT SUM(rows) FROM sys.partitions WHERE index_id IN (0, 1) AND object_id = " + id + ";");
                if (rows != null && !(rows is DBNull)) t.Rows = Convert.ToInt64(rows);
                var pages = Scalar(conn, "SELECT SUM(a.used_pages) FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = CASE WHEN a.type = 2 THEN p.partition_id ELSE p.hobt_id END " +
                                         "WHERE p.index_id IN (0, 1) AND p.object_id = " + id + ";");
                if (pages != null && !(pages is DBNull)) t.Bytes = Convert.ToInt64(pages) * 8192;
            }
            catch (Exception ex) { Log.Error("parquet export: table size", ex); }
            return t;
        }

        private static void Classify(Column c, bool clr)
        {
            switch (c.BaseType)
            {
                case "numeric": c.BaseType = "decimal"; break;
                case "money": c.BaseType = "decimal"; c.Precision = 19; c.Scale = 4; break;
                case "smallmoney": c.BaseType = "decimal"; c.Precision = 10; c.Scale = 4; break;
                case "datetime2": case "time":
                    if (c.Scale == 7) c.Note = "cut to microseconds (6 decimals; the column has 7)";
                    break;
                case "datetimeoffset": c.Note = "converted to UTC; the original offset is not kept" + (c.Scale == 7 ? "; cut to microseconds" : ""); break;
                case "uniqueidentifier": case "xml": case "json": case "vector": c.Note = "exported as text"; break;
                case "hierarchyid": c.Note = "exported as text, such as /1/2/"; break;
                case "geography": case "geometry": c.Note = "exported as text (WKT); the SRID is not kept"; break;
                case "sql_variant": c.Note = "exported as text; each value's own type is not kept"; break;
                case "bit": case "tinyint": case "smallint": case "int": case "bigint": case "real": case "float": case "decimal":
                case "date": case "datetime": case "smalldatetime":
                case "char": case "varchar": case "nchar": case "nvarchar": case "text": case "ntext": case "sysname":
                case "binary": case "varbinary": case "image": case "timestamp":
                    break;
                default:
                    c.LeftOut = true;
                    c.Note = clr ? "left out: CLR type" : "left out: type not supported";
                    break;
            }
        }

        private static string SelectSql(Table t) =>
            "SELECT " + string.Join(", ", t.Columns.Where(c => !c.LeftOut).Select(c =>
            {
                string q = ExcelImport.Quote(c.Name);
                switch (c.BaseType)
                {
                    case "hierarchyid": case "geography": case "geometry": return q + ".ToString() AS " + q;
                    case "sql_variant": case "xml": case "json": case "vector": return "CONVERT(nvarchar(max), " + q + ") AS " + q;
                    default: return q;
                }
            })) + " FROM " + t.FullName + ";";

        // ------------------------------------------------------------------ columns

        private abstract class ColumnWriter
        {
            public DataField Field;
            public abstract int Add(IDataRecord r, int i);   // returns roughly how many bytes it holds in memory
            public abstract DataColumn Take();
        }

        private sealed class ValueWriter<T> : ColumnWriter where T : struct
        {
            private readonly Func<IDataRecord, int, T> _get;
            private readonly List<T> _values = new List<T>();
            private readonly List<T?> _nullable;
            public ValueWriter(DataField field, Func<IDataRecord, int, T> get) { Field = field; _get = get; _nullable = field.IsNullable ? new List<T?>() : null; }
            public override int Add(IDataRecord r, int i)
            {
                if (_nullable == null) _values.Add(_get(r, i));
                else _nullable.Add(r.IsDBNull(i) ? (T?)null : _get(r, i));
                return 16;
            }
            public override DataColumn Take()
            {
                var c = _nullable == null ? new DataColumn(Field, _values.ToArray()) : new DataColumn(Field, _nullable.ToArray());
                _values.Clear(); _nullable?.Clear();
                return c;
            }
        }

        private sealed class TextColumnWriter : ColumnWriter
        {
            private readonly List<string> _values = new List<string>();
            public TextColumnWriter(DataField field) { Field = field; }
            public override int Add(IDataRecord r, int i)
            {
                object v = r.IsDBNull(i) ? null : r.GetValue(i);
                var s = v as string ?? (v == null ? null : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
                _values.Add(s);
                return 32 + 2 * (s?.Length ?? 0);
            }
            public override DataColumn Take() { var c = new DataColumn(Field, _values.ToArray()); _values.Clear(); return c; }
        }

        private sealed class BinaryColumnWriter : ColumnWriter
        {
            private readonly List<byte[]> _values = new List<byte[]>();
            public BinaryColumnWriter(DataField field) { Field = field; }
            public override int Add(IDataRecord r, int i) { var b = r.IsDBNull(i) ? null : (byte[])r.GetValue(i); _values.Add(b); return 32 + (b?.Length ?? 0); }
            public override DataColumn Take() { var c = new DataColumn(Field, _values.ToArray()); _values.Clear(); return c; }
        }

        private static ColumnWriter WriterFor(Column c)
        {
            string n = c.Name; bool nul = c.Nullable;
            DataField f<T>() => new DataField(n, typeof(T), nul);
            switch (c.BaseType)
            {
                case "bit": return new ValueWriter<bool>(f<bool>(), (r, i) => r.GetBoolean(i));
                case "tinyint": return new ValueWriter<byte>(f<byte>(), (r, i) => r.GetByte(i));
                case "smallint": return new ValueWriter<short>(f<short>(), (r, i) => r.GetInt16(i));
                case "int": return new ValueWriter<int>(f<int>(), (r, i) => r.GetInt32(i));
                case "bigint": return new ValueWriter<long>(f<long>(), (r, i) => r.GetInt64(i));
                case "real": return new ValueWriter<float>(f<float>(), (r, i) => r.GetFloat(i));
                case "float": return new ValueWriter<double>(f<double>(), (r, i) => r.GetDouble(i));
                case "decimal":
                    return new ValueWriter<decimal>(new DecimalDataField(n, c.Precision, c.Scale, isNullable: nul), (r, i) =>
                    {
                        try { return r.GetDecimal(i); }
                        catch (OverflowException) { throw new InvalidDataException($"Column \"{n}\" has a number with more than about 28 digits, which can't be exported without rounding."); }
                    });
                case "date":
                    return new ValueWriter<DateTime>(new DateTimeDataField(n, DateTimeFormat.Date, isNullable: nul), (r, i) => r.GetDateTime(i));
                case "datetime": case "smalldatetime": case "datetime2":
                    if (Millis(c)) return new ValueWriter<DateTime>(new DateTimeDataField(n, DateTimeFormat.Timestamp, isAdjustedToUTC: false, unit: DateTimeTimeUnit.Millis, isNullable: nul), (r, i) => r.GetDateTime(i));
                    return new ValueWriter<long>(f<long>(), (r, i) => Micros(r.GetDateTime(i)));       // labelled as a timestamp by MarkTimestamps
                case "datetimeoffset":
                    return new ValueWriter<long>(f<long>(), (r, i) => Micros(((DateTimeOffset)r.GetValue(i)).UtcDateTime));
                case "time":
                    return new ValueWriter<TimeSpan>(new TimeSpanDataField(n, TimeSpanFormat.MicroSeconds, isNullable: nul), (r, i) => (TimeSpan)r.GetValue(i));
                case "binary": case "varbinary": case "image": case "timestamp":
                    return new BinaryColumnWriter(new DataField(n, typeof(byte[]), nul));
                default:
                    return new TextColumnWriter(new DataField(n, typeof(string), nul));
            }
        }

        private static bool Millis(Column c) => c.BaseType == "datetime" || c.BaseType == "smalldatetime" || (c.BaseType == "datetime2" && c.Scale <= 3);

        private static bool IsMicros(Column c) => !c.LeftOut && !Millis(c) && (c.BaseType == "datetime2" || c.BaseType == "datetimeoffset");
        private static bool HasMicros(Table t) => t.Columns.Any(IsMicros);

        private static readonly long Epoch = new DateTime(1970, 1, 1).Ticks;
        private static long Micros(DateTime d) => d.Ticks / 10 - Epoch / 10;   // both positive: rounds down, also before 1970

        /// <summary>
        /// Parquet.Net 5.4.0 writes only millisecond timestamps on .NET Framework (microseconds throw "Unexpected
        /// TimeUnit"). In the file a microsecond timestamp is a plain int64 whose column is labelled TIMESTAMP, so
        /// those columns are written as int64 and labelled here, before the footer is written. The footer is a private
        /// field, so it is reached by reflection; the version is pinned, and if it ever moves the export fails rather
        /// than writing a file of unlabelled numbers.
        /// </summary>
        private static void MarkTimestamps(ParquetWriter w, Table t)
        {
            var micros = t.Columns.Where(IsMicros).ToList();
            if (micros.Count == 0) return;
            const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var footer = typeof(ParquetWriter).GetField("_footer", Private)?.GetValue(w);
            var meta = footer?.GetType().GetField("_fileMeta", Private)?.GetValue(footer) as Parquet.Meta.FileMetaData;
            foreach (var c in micros)
            {
                var e = meta?.Schema.FirstOrDefault(x => x.Name == c.Name && x.Type == Parquet.Meta.Type.INT64)
                        ?? throw new NotSupportedException("The timestamp columns could not be written.");
                bool utc = c.BaseType == "datetimeoffset";
                e.LogicalType = new Parquet.Meta.LogicalType { TIMESTAMP = new Parquet.Meta.TimestampType { IsAdjustedToUTC = utc, Unit = new Parquet.Meta.TimeUnit { MICROS = new Parquet.Meta.MicroSeconds() } } };
                e.ConvertedType = utc ? Parquet.Meta.ConvertedType.TIMESTAMP_MICROS : (Parquet.Meta.ConvertedType?)null;
            }
        }

        // ------------------------------------------------------------------ export

        /// <summary>Returns the number of rows written. Nothing is left on disk if it throws.</summary>
        public static async Task<long> RunAsync(IDbConnection conn, Table t, string path, IProgress<long> progress, CancellationToken ct)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            long rows = 0;
            try
            {
                var writers = t.Columns.Where(c => !c.LeftOut).Select(WriterFor).ToArray();
                // Parquet.Net 5.4.0 can't decode delta-packed timestamps (import works around it since 0.6.1; 0.6.0 and
                // readers built on this Parquet.Net can't), so write them plain.
                var options = ParquetImport.Options();
                options.UseDeltaBinaryPackedEncoding = !HasMicros(t);
                using (var cmd = Command(conn, SelectSql(t), timeout: 0))   // no timeout; Cancel stops it
                using (ct.Register(() => { try { cmd.Cancel(); } catch { } }))
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16))
                using (var w = await ParquetWriter.CreateAsync(new ParquetSchema(writers.Select(x => (Field)x.Field).ToArray()), fs, options, false, ct))
                {
                    w.CompressionMethod = CompressionMethod.Snappy;
                    using (var r = cmd.ExecuteReader())
                    {
                        int inGroup = 0; long held = 0;
                        while (r.Read())
                        {
                            for (int i = 0; i < writers.Length; i++) held += writers[i].Add(r, i);
                            rows++; inGroup++;
                            if (inGroup >= Limits.ParquetExportRowsPerGroup || held >= Limits.ParquetExportBytesPerGroup)
                            { await WriteGroupAsync(w, writers, ct); inGroup = 0; held = 0; }
                            if (rows % 5000 == 0) { ct.ThrowIfCancellationRequested(); progress?.Report(rows); }
                        }
                        ct.ThrowIfCancellationRequested();
                        if (inGroup > 0) await WriteGroupAsync(w, writers, ct);
                    }
                    MarkTimestamps(w, t);
                }
                // Read the finished file's footer back before it replaces anything.
                using (var fs = File.OpenRead(temp))
                using (var check = await ParquetReader.CreateAsync(fs, ParquetImport.Options(), true, ct))
                    if ((check.Metadata?.NumRows ?? 0) != rows) throw new InvalidDataException("The file that was written did not read back correctly.");
                ct.ThrowIfCancellationRequested();
                if (File.Exists(path)) File.Replace(temp, path, null);   // the Save dialog already asked
                else File.Move(temp, path);
                return rows;
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }   // a cancelled query surfaces as a SqlException
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception ex) { Log.Error("parquet export: delete the temporary file", ex); } }
        }

        private static async Task WriteGroupAsync(ParquetWriter w, ColumnWriter[] writers, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using (var g = w.CreateRowGroup())
                foreach (var x in writers) await g.WriteColumnAsync(x.Take(), ct);
        }

        private static IDbCommand Command(IDbConnection conn, string sql, int timeout = 60)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql; cmd.CommandType = CommandType.Text; cmd.CommandTimeout = timeout;
            return cmd;
        }

        private static object Scalar(IDbConnection conn, string sql) { using (var cmd = Command(conn, sql)) return cmd.ExecuteScalar(); }
    }
}
