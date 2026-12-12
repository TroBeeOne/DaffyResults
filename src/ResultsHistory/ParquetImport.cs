using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Parquet;
using Parquet.Schema;

namespace ResultsHistory
{
    /// <summary>
    /// One Parquet file, several picked together, or a folder of them (a table split into part files, as Spark,
    /// Databricks, Hive and others write it) as ONE temp table. Read straight from disk, never held in memory whole.
    ///
    /// First pass (Survey): every file's footer (schema and row count, a few KB each). The schemas are combined by
    /// column name: a column missing from some files is NULL there, compatible types widen (int + bigint = bigint),
    /// incompatible ones stop the load with the reason. Hive-style folders (year=2026/month=12) become columns.
    /// Text and binary widths are not in the schema, so (unless switched off) only those columns are read to
    /// measure their longest value. Nested columns (lists, structs, maps) are left out and said so.
    ///
    /// Second pass (ParquetRows): file by file, row group by row group, so about one row group is in memory.
    ///
    /// A Delta Lake or Iceberg table folder is refused: its folder holds Parquet files that are no longer part of
    /// the table, so loading all of them would give wrong rows.
    /// </summary>
    internal static class ParquetImport
    {
        private static readonly string[] Extensions = { ".parquet", ".parq", ".pq" };
        public static bool IsParquet(string path) => Extensions.Contains(Path.GetExtension(path)?.ToLowerInvariant());

        private const string HiveDefaultPartition = "__HIVE_DEFAULT_PARTITION__";

        // ------------------------------------------------------------------ types

        private enum T { Bit, TinyInt, SmallInt, Int, BigInt, UBigInt, Real, Float, Decimal, Date, DateTime2, Time, Guid, Text, Binary }

        private sealed class PType
        {
            public T T;
            public int Precision, Scale;    // Decimal: precision and scale. DateTime2 / Time: fractional digits.
            public bool Utc;                // DateTime2: the file says the values are UTC
            public string Source;           // as the file describes it

            public PType With(Action<PType> change) { var p = (PType)MemberwiseClone(); change(p); return p; }
        }

        private static bool IsInteger(T t) => t >= T.TinyInt && t <= T.UBigInt;
        private static int Digits(T t) => t == T.TinyInt ? 3 : t == T.SmallInt ? 5 : t == T.Int ? 10 : t == T.BigInt ? 19 : 20;

        /// <summary>The SQL type for a top-level column, or null (and why) when it can't be loaded.</summary>
        private static PType TypeOf(DataField f, out string why)
        {
            why = null;
            var clr = Nullable.GetUnderlyingType(f.ClrType) ?? f.ClrType;
            switch (f)
            {
                case DecimalDataField d:
                    if (d.Precision > 38) { why = $"decimal({d.Precision},{d.Scale}) is wider than SQL Server's decimal(38)"; return null; }
                    if (clr != typeof(decimal)) { why = "decimal type not supported"; return null; }
                    return new PType { T = T.Decimal, Precision = Math.Max(1, d.Precision), Scale = d.Scale, Source = $"decimal({d.Precision},{d.Scale})" };
                case DateTimeDataField dt:
                    if (dt.DateTimeFormat == DateTimeFormat.Date) return new PType { T = T.Date, Source = "date" };
                    int digits = dt.DateTimeFormat == DateTimeFormat.Impala ? 7
                               : dt.Unit == DateTimeTimeUnit.Millis ? 3 : dt.Unit == DateTimeTimeUnit.Micros ? 6 : 7;
                    return new PType { T = T.DateTime2, Precision = digits, Utc = dt.IsAdjustedToUTC, Source = "timestamp" + (dt.IsAdjustedToUTC ? " (UTC)" : "") };
                case TimeSpanDataField ts:
                    return new PType { T = T.Time, Precision = ts.TimeSpanFormat == TimeSpanFormat.MilliSeconds ? 3 : 6, Source = "time" };
            }
            if (clr == typeof(bool)) return new PType { T = T.Bit, Source = "boolean" };
            if (clr == typeof(sbyte)) return new PType { T = T.SmallInt, Source = "int8" };
            if (clr == typeof(byte)) return new PType { T = T.TinyInt, Source = "uint8" };
            if (clr == typeof(short)) return new PType { T = T.SmallInt, Source = "int16" };
            if (clr == typeof(ushort)) return new PType { T = T.Int, Source = "uint16" };
            if (clr == typeof(int)) return new PType { T = T.Int, Source = "int32" };
            if (clr == typeof(uint)) return new PType { T = T.BigInt, Source = "uint32" };
            if (clr == typeof(long)) return new PType { T = T.BigInt, Source = "int64" };
            if (clr == typeof(ulong)) return new PType { T = T.UBigInt, Source = "uint64" };
            if (clr == typeof(float)) return new PType { T = T.Real, Source = "float" };
            if (clr == typeof(double)) return new PType { T = T.Float, Source = "double" };
            if (clr == typeof(decimal)) return new PType { T = T.Decimal, Precision = 38, Scale = 18, Source = "decimal" };
            if (clr == typeof(DateTime)) return new PType { T = T.DateTime2, Precision = 7, Source = "timestamp" };
            if (clr == typeof(TimeSpan)) return new PType { T = T.Time, Precision = 7, Source = "time" };
            if (clr == typeof(Guid)) return new PType { T = T.Guid, Source = "uuid" };
            if (clr == typeof(string)) return new PType { T = T.Text, Source = "string" };
            if (clr == typeof(byte[])) return new PType { T = T.Binary, Source = "binary" };
            why = clr.Name + " values are not supported";
            return null;
        }

        /// <summary>One type both files' values fit in, or null when they don't mix (text and numbers, say).</summary>
        private static PType Merge(PType a, PType b)
        {
            if (a.T == b.T)
            {
                if (a.T == T.Decimal) return MergeDecimal(a.Precision - a.Scale, Math.Max(a.Scale, b.Scale), b.Precision - b.Scale, a);
                if (a.T == T.DateTime2 || a.T == T.Time) return a.With(p => { p.Precision = Math.Max(a.Precision, b.Precision); p.Utc = a.Utc || b.Utc; });
                return a;
            }
            if (IsInteger(a.T) && IsInteger(b.T)) return a.T > b.T ? a : b;
            if (a.T == T.Decimal && IsInteger(b.T)) return MergeDecimal(a.Precision - a.Scale, a.Scale, Digits(b.T), a);
            if (b.T == T.Decimal && IsInteger(a.T)) return MergeDecimal(b.Precision - b.Scale, b.Scale, Digits(a.T), b);
            bool numeric(T t) => IsInteger(t) || t == T.Decimal || t == T.Real || t == T.Float;
            if (numeric(a.T) && numeric(b.T)) return new PType { T = T.Float, Source = a.Source + " / " + b.Source };
            if ((a.T == T.Date && b.T == T.DateTime2) || (a.T == T.DateTime2 && b.T == T.Date)) return a.T == T.DateTime2 ? a : b;
            return null;
        }

        private static PType MergeDecimal(int intDigitsA, int scale, int intDigitsB, PType basis)
        {
            int intDigits = Math.Max(intDigitsA, intDigitsB);
            if (intDigits + scale > 38) return new PType { T = T.Float, Source = basis.Source };
            return basis.With(p => { p.Precision = Math.Max(1, intDigits + scale); p.Scale = scale; });
        }

        private static string SqlTypeOf(PType p, int maxLen, bool measured)
        {
            switch (p.T)
            {
                case T.Bit: return "bit";
                case T.TinyInt: return "tinyint";
                case T.SmallInt: return "smallint";
                case T.Int: return "int";
                case T.BigInt: return "bigint";
                case T.UBigInt: return "decimal(20,0)";
                case T.Real: return "real";
                case T.Float: return "float";
                case T.Decimal: return $"decimal({p.Precision},{p.Scale})";
                case T.Date: return "date";
                case T.DateTime2: return $"datetime2({p.Precision})";
                case T.Time: return $"time({p.Precision})";
                case T.Guid: return "uniqueidentifier";
                case T.Binary: return !measured || maxLen > 8000 ? "varbinary(max)" : $"varbinary({Math.Max(1, maxLen)})";
                default: return !measured || maxLen > 4000 ? "nvarchar(max)" : $"nvarchar({Math.Max(1, maxLen)})";
            }
        }

        private static Type ClrOf(T t)
        {
            switch (t)
            {
                case T.Bit: return typeof(bool);
                case T.TinyInt: return typeof(byte);
                case T.SmallInt: return typeof(short);
                case T.Int: return typeof(int);
                case T.BigInt: return typeof(long);
                case T.UBigInt: case T.Decimal: return typeof(decimal);
                case T.Real: return typeof(float);
                case T.Float: return typeof(double);
                case T.Date: case T.DateTime2: return typeof(DateTime);
                case T.Time: return typeof(TimeSpan);
                case T.Guid: return typeof(Guid);
                case T.Binary: return typeof(byte[]);
                default: return typeof(string);
            }
        }

        /// <summary>A value as read by Parquet.Net, as the column's SQL type wants it.</summary>
        private static object Convert(object v, T t)
        {
            if (v == null) return DBNull.Value;
            var inv = CultureInfo.InvariantCulture;
            switch (t)
            {
                case T.Bit: return (bool)v;
                case T.TinyInt: return System.Convert.ToByte(v, inv);
                case T.SmallInt: return System.Convert.ToInt16(v, inv);
                case T.Int: return System.Convert.ToInt32(v, inv);
                case T.BigInt: return System.Convert.ToInt64(v, inv);
                case T.UBigInt: case T.Decimal: return System.Convert.ToDecimal(v, inv);
                case T.Real: return System.Convert.ToSingle(v, inv);
                case T.Float: return System.Convert.ToDouble(v, inv);
                case T.Date: return ((DateTime)v).Date;
                case T.DateTime2: return (DateTime)v;
                case T.Time: return (TimeSpan)v;
                default: return v;   // Guid, string, byte[]
            }
        }

        // ------------------------------------------------------------------ what the survey keeps for the second pass

        private sealed class Part
        {
            public string Path;
            public long Rows;
            public object[] PartitionValues;    // per partition column, typed (DBNull for none)
            public string[] PartitionText;      // as in the folder name (null for none)
        }

        private sealed class OutCol
        {
            public string SourceName;           // column name in the files, or partition key
            public int PartitionIndex = -1;     // >= 0: a partition folder column
            public PType Type;
            public int MaxLen;                  // Text: characters; Binary: bytes
            public string FirstFile;            // where its type was first seen (for messages)
        }

        private sealed class ParquetSet
        {
            public List<Part> Files;
            public List<OutCol> Cols;
        }

        // ------------------------------------------------------------------ first pass

        /// <summary>Survey a Parquet selection: one file, several files, or one folder. Always one table.</summary>
        /// <param name="measureText">Read the text and binary columns to size them; otherwise they are (max).</param>
        public static ExcelImport.SheetInfo Survey(IReadOnlyList<string> paths, bool measureText, CancellationToken ct, Action<string> progress)
        {
            var info = new ExcelImport.SheetInfo();
            try { SurveyInto(info, paths, measureText, ct, progress); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { info.Problem = ExcelImport.FirstLine((ex is AggregateException a ? a.InnerException ?? ex : ex).Message); info.Columns.Clear(); }
            return info;
        }

        private static void SurveyInto(ExcelImport.SheetInfo info, IReadOnlyList<string> paths, bool measureText, CancellationToken ct, Action<string> progress)
        {
            // --- which files, and the folder their partition columns are read below
            string root;
            List<string> files;
            if (paths.Count == 1 && Directory.Exists(paths[0]))
            {
                root = Path.GetFullPath(paths[0]).TrimEnd('\\', '/');
                string folder = Path.GetFileName(root);
                info.Sheet = folder.Length > 0 ? folder + "\\" : root;
                info.NameHint = folder;
                CheckNotTableFormat(root, root);
                files = new List<string>();
                progress?.Invoke("Looking for Parquet files in " + info.Sheet + "…");
                FindFiles(root, files, ct);
                if (files.Count == 0) throw new InvalidDataException("No Parquet files (.parquet) were found in this folder or the folders below it.");
            }
            else
            {
                files = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                if (files.Any(f => !IsParquet(f))) throw new InvalidDataException("Only Parquet files can be loaded together as one table.");
                root = CommonFolder(files);
                CheckNotTableFormat(root, files[0]);
                info.Sheet = files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} files in {Path.GetFileName(root)}\\";
                info.NameHint = files.Count == 1 ? StripParquetSuffixes(Path.GetFileName(files[0])) : Path.GetFileName(root);
            }

            // --- partition folders (key=value) below the root
            var partKeys = new List<string>();
            var partsOf = new List<List<KeyValuePair<string, string>>>();
            foreach (var f in files)
            {
                var kv = PartitionsOf(root, f);
                foreach (var p in kv) if (!partKeys.Contains(p.Key, StringComparer.OrdinalIgnoreCase)) partKeys.Add(p.Key);
                partsOf.Add(kv);
            }

            // --- every footer: row counts and schemas, combined by column name
            var cols = new List<OutCol>();
            var byName = new Dictionary<string, OutCol>(StringComparer.OrdinalIgnoreCase);
            var leftOut = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // column -> why
            var set = new ParquetSet { Files = new List<Part>(), Cols = cols };
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i % 20 == 0) progress?.Invoke($"Reading Parquet schemas: file {i + 1:N0} of {files.Count:N0}…");
                string file = files[i];
                ParquetSchema schema; long rows;
                try
                {
                    using (var fs = OpenRead(file))
                    using (var reader = Sync(() => ParquetReader.CreateAsync(fs, Options(), true, ct)))
                    {
                        schema = reader.Schema;
                        rows = reader.Metadata?.NumRows ?? 0;
                        if (UnsupportedCodec(reader.Metadata) is string codec)
                            throw new UnsupportedCodecException($"{Path.GetFileName(file)} is compressed with {codec}, which can't be read here. Snappy, Gzip, Zstd and uncompressed Parquet files can; save it again with one of those.");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (UnsupportedCodecException) { throw; }
                catch (Exception ex) { throw new InvalidDataException($"{Path.GetFileName(file)} could not be read as Parquet: {ExcelImport.FirstLine(Inner(ex).Message)}"); }

                set.Files.Add(new Part { Path = file, Rows = rows });
                foreach (var field in schema.Fields)
                {
                    if (leftOut.ContainsKey(field.Name)) continue;
                    if (!(field is DataField df) || df.IsArray)
                    {
                        leftOut[field.Name] = field.SchemaType == SchemaType.List || (field is DataField d2 && d2.IsArray) ? "list"
                                            : field.SchemaType == SchemaType.Map ? "map" : "struct";
                        if (byName.TryGetValue(field.Name, out var gone)) { cols.Remove(gone); byName.Remove(field.Name); }
                        continue;
                    }
                    var type = TypeOf(df, out var why);
                    if (type == null)
                    {
                        leftOut[field.Name] = why;
                        if (byName.TryGetValue(field.Name, out var gone)) { cols.Remove(gone); byName.Remove(field.Name); }
                        continue;
                    }
                    if (!byName.TryGetValue(field.Name, out var col))
                    {
                        col = new OutCol { SourceName = field.Name, Type = type, FirstFile = Path.GetFileName(file) };
                        byName[field.Name] = col;
                        cols.Add(col);
                    }
                    else
                    {
                        var merged = Merge(col.Type, type);
                        if (merged == null)
                            throw new InvalidDataException($"Column \"{field.Name}\" is {col.Type.Source} in {col.FirstFile} but {type.Source} in {Path.GetFileName(file)}; they can't be loaded into one column.");
                        col.Type = merged;
                    }
                }
            }

            // --- partition columns (after the data columns; a name the files already have stays the file's)
            for (int k = 0; k < partKeys.Count; k++)
            {
                string key = partKeys[k];
                var texts = partsOf.Select(kv => kv.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value)
                                   .Select(v => v == HiveDefaultPartition ? null : v).ToArray();
                for (int i = 0; i < set.Files.Count; i++)
                {
                    var part = set.Files[i];
                    if (part.PartitionText == null) part.PartitionText = new string[partKeys.Count];
                    part.PartitionText[k] = texts[i];
                }
                if (byName.ContainsKey(key) || leftOut.ContainsKey(key)) continue;
                var type = PartitionType(texts, out int maxLen);
                var col = new OutCol { SourceName = key, PartitionIndex = k, Type = type, MaxLen = maxLen, FirstFile = "folder names" };
                byName[key] = col;
                cols.Add(col);
            }
            foreach (var part in set.Files)
            {
                part.PartitionValues = new object[partKeys.Count];
                for (int k = 0; k < partKeys.Count; k++)
                {
                    var col = cols.FirstOrDefault(c => c.PartitionIndex == k);
                    part.PartitionValues[k] = col == null ? DBNull.Value : PartitionValue(part.PartitionText?[k], col.Type.T);
                }
            }

            if (cols.Count == 0)
                throw new InvalidDataException("No columns can be loaded" + (leftOut.Count > 0 ? " (left out: " + string.Join(", ", leftOut.Keys) + ")." : "."));

            // --- text and binary widths
            bool measured = false;
            if (measureText && cols.Any(c => c.PartitionIndex < 0 && (c.Type.T == T.Text || c.Type.T == T.Binary)))
            {
                Measure(set, ct, progress);
                measured = true;
            }

            // --- the columns as the dialog and the loader see them
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cols.Count; i++)
            {
                var c = cols[i];
                string name = c.SourceName.Length > 128 ? c.SourceName.Substring(0, 128) : c.SourceName;
                if (name.Length == 0) name = "column_" + (i + 1);
                for (int d = 2; !names.Add(name); d++) name = (name.Length > 120 ? name.Substring(0, 120) : name) + "_" + d;
                bool sized = c.PartitionIndex >= 0 || measured;
                info.Columns.Add(new ExcelImport.Column
                {
                    Ordinal = i,
                    Name = name,
                    Kind = c.Type.T == T.Text ? ExcelImport.Kind.Text : ExcelImport.Kind.Empty,
                    MaxTextLength = c.MaxLen,
                    SqlTypeOverride = SqlTypeOf(c.Type, c.MaxLen, sized),
                    ClrType = ClrOf(c.Type.T),
                    Source = c.PartitionIndex >= 0 ? "folder " + c.SourceName + "=…" : c.Type.Source,
                });
            }
            info.Rows = set.Files.Sum(f => f.Rows);
            info.Tag = set;
            var notes = new List<string>();
            if (files.Count > 1) notes.Add($"{files.Count:N0} files");
            if (partKeys.Count > 0) notes.Add("partition columns from folder names: " + string.Join(", ", partKeys));
            if (leftOut.Count > 0) notes.Add("left out: " + string.Join(", ", leftOut.Select(p => $"{p.Key} ({p.Value})")));
            if (cols.Any(c => c.Type.T == T.DateTime2 && c.Type.Utc)) notes.Add("UTC timestamps are loaded as UTC");
            info.Note = notes.Count == 0 ? null : string.Join("; ", notes);
        }

        private static void Measure(ParquetSet set, CancellationToken ct, Action<string> progress)
        {
            var wanted = set.Cols.Where(c => c.PartitionIndex < 0 && (c.Type.T == T.Text || c.Type.T == T.Binary)).ToList();
            for (int i = 0; i < set.Files.Count; i++)
            {
                progress?.Invoke($"Measuring text columns: file {i + 1:N0} of {set.Files.Count:N0}…");
                using (var fs = OpenRead(set.Files[i].Path))
                using (var reader = Sync(() => ParquetReader.CreateAsync(fs, Options(), true, ct)))
                {
                    var fields = TopLevelFields(reader.Schema);
                    for (int g = 0; g < reader.RowGroupCount; g++)
                    {
                        using (var group = reader.OpenRowGroupReader(g))
                        {
                            foreach (var col in wanted)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (!fields.TryGetValue(col.SourceName, out var field)) continue;
                                var data = Sync(() => group.ReadColumnAsync(field, ct)).Data;
                                int max = col.MaxLen;
                                if (data is string[] strings) { foreach (var s in strings) if (s != null && s.Length > max) max = s.Length; }
                                else if (data is byte[][] blobs) { foreach (var b in blobs) if (b != null && b.Length > max) max = b.Length; }
                                col.MaxLen = max;
                            }
                        }
                    }
                }
            }
        }

        // ------------------------------------------------------------------ files and folders

        private static void FindFiles(string folder, List<string> into, CancellationToken ct, bool top = true)
        {
            ct.ThrowIfCancellationRequested();
            List<string> files, folders;
            try
            {
                files = Directory.EnumerateFiles(folder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                folders = Directory.EnumerateDirectories(folder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex) when (!top && (ex is UnauthorizedAccessException || ex is IOException))
            {
                Log.Info("Parquet: skipped a folder that can't be read: " + ExcelImport.FirstLine(ex.Message));
                return;
            }
            foreach (var f in files)
            {
                string name = Path.GetFileName(f);
                if (name.StartsWith("_") || name.StartsWith(".") || !IsParquet(f)) continue;   // _SUCCESS, .crc, _committed_...
                if (new FileInfo(f).Length == 0) continue;
                into.Add(f);
            }
            foreach (var d in folders)
            {
                string name = Path.GetFileName(d);
                if (name.StartsWith("_") || name.StartsWith(".")) continue;                    // _temporary, .spark-staging
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;     // junctions and links: no loops
                FindFiles(d, into, ct, top: false);
            }
        }

        /// <summary>Refuse Delta Lake and Iceberg tables: the folder itself, or any folder above the files.</summary>
        private static void CheckNotTableFormat(string root, string firstFile)
        {
            for (var dir = Directory.Exists(firstFile) ? firstFile : Path.GetDirectoryName(firstFile); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "_delta_log")))
                    throw new InvalidDataException($"\"{dir}\" is a Delta Lake table (it has a _delta_log folder). Its folder also holds Parquet files that were removed from the table, so loading the files would give wrong rows. Export it to plain Parquet first.");
                var meta = Path.Combine(dir, "metadata");
                if (Directory.Exists(meta) && Directory.EnumerateFiles(meta, "*.metadata.json").Any())
                    throw new InvalidDataException($"\"{dir}\" is an Apache Iceberg table (it has metadata\\*.metadata.json). Its folder can hold Parquet files that are no longer part of the table, so loading the files would give wrong rows. Export it to plain Parquet first.");
                if (dir.Length <= 3) break;
            }
        }

        private static string CommonFolder(List<string> files)
        {
            string common = Path.GetDirectoryName(files[0]);
            foreach (var f in files.Skip(1))
                while (common != null && !Path.GetDirectoryName(f).StartsWith(common.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                                      && !string.Equals(Path.GetDirectoryName(f), common, StringComparison.OrdinalIgnoreCase))
                    common = Path.GetDirectoryName(common);
            return (common ?? Path.GetPathRoot(files[0])).TrimEnd('\\', '/');
        }

        /// <summary>key=value folder names between the root and the file, in order.</summary>
        private static List<KeyValuePair<string, string>> PartitionsOf(string root, string file)
        {
            var result = new List<KeyValuePair<string, string>>();
            string dir = Path.GetDirectoryName(file) ?? "";
            if (dir.Length <= root.Length || !dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return result;
            foreach (var segment in dir.Substring(root.Length).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = segment.IndexOf('=');
                if (eq <= 0) continue;
                string key = segment.Substring(0, eq), value;
                try { value = Uri.UnescapeDataString(segment.Substring(eq + 1)); } catch { value = segment.Substring(eq + 1); }
                result.RemoveAll(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
                result.Add(new KeyValuePair<string, string>(key, value));
            }
            return result;
        }

        /// <summary>Partition values are folder names: whole numbers, ISO dates, or text.</summary>
        private static PType PartitionType(string[] values, out int maxLen)
        {
            maxLen = 0;
            var present = values.Where(v => v != null).ToList();
            foreach (var v in present) maxLen = Math.Max(maxLen, v.Length);
            if (present.Count > 0 && present.All(v => IsWholeNumber(v) && int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)))
                return new PType { T = T.Int, Source = "folder" };
            if (present.Count > 0 && present.All(v => IsWholeNumber(v) && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)))
                return new PType { T = T.BigInt, Source = "folder" };
            if (present.Count > 0 && present.All(v => DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                return new PType { T = T.Date, Source = "folder" };
            return new PType { T = T.Text, Source = "folder" };
        }

        // "007" stays text (a code, not a number), like the CSV import.
        private static bool IsWholeNumber(string v)
        {
            string digits = v.StartsWith("-") ? v.Substring(1) : v;
            return digits.Length > 0 && digits.All(char.IsDigit) && !(digits.Length > 1 && digits[0] == '0');
        }

        private static object PartitionValue(string text, T t)
        {
            if (text == null) return DBNull.Value;
            var inv = CultureInfo.InvariantCulture;
            switch (t)
            {
                case T.Int: return int.Parse(text, NumberStyles.AllowLeadingSign, inv);
                case T.BigInt: return long.Parse(text, NumberStyles.AllowLeadingSign, inv);
                case T.Date: return DateTime.ParseExact(text, "yyyy-MM-dd", inv, DateTimeStyles.None);
                default: return text;
            }
        }

        private static string StripParquetSuffixes(string fileName)
        {
            string n = Path.GetFileNameWithoutExtension(fileName);
            foreach (var codec in new[] { ".snappy", ".gz", ".gzip", ".zstd", ".zst", ".lz4", ".brotli", ".c000" })
                if (n.EndsWith(codec, StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - codec.Length);
            return n;
        }

        // ------------------------------------------------------------------ Parquet.Net plumbing

        private sealed class UnsupportedCodecException : IOException { public UnsupportedCodecException(string m) : base(m) { } }

        /// <summary>The first compression in the file that can't be read here (from the footer), or null.</summary>
        private static string UnsupportedCodec(Parquet.Meta.FileMetaData meta)
        {
            foreach (var group in meta?.RowGroups ?? new List<Parquet.Meta.RowGroup>())
                foreach (var chunk in group.Columns ?? new List<Parquet.Meta.ColumnChunk>())
                {
                    var codec = chunk.MetaData?.Codec;
                    if (codec == null) continue;
                    switch (codec.Value)
                    {
                        case Parquet.Meta.CompressionCodec.UNCOMPRESSED:
                        case Parquet.Meta.CompressionCodec.SNAPPY:
                        case Parquet.Meta.CompressionCodec.GZIP:
                            continue;
                        case Parquet.Meta.CompressionCodec.ZSTD:
                            if (_managedZstd) continue;
                            return "Zstd";
                        default:
                            return codec.Value.ToString().Replace("_RAW", "");
                    }
                }
            return null;
        }

        internal static ParquetOptions Options() { UseManagedCodecs(); return new ParquetOptions(); }

        private static bool _codecsChecked, _managedZstd;

        /// <summary>
        /// Parquet.Net 5.4.0 decompresses through IronCompress, which prefers its native library (not shipped) and,
        /// without it, in its .NET Standard build only admits Snappy and Gzip as managed, although its managed code
        /// also handles Zstd (ZstdSharp, pure C#). Its public ForcePlatform = Managed switch makes it use that code
        /// for all three. Parquet.Net keeps its IronCompress instance in a private static field, so it is reached by
        /// reflection; the version is pinned. If that ever fails, Zstd files report "not available" and nothing
        /// else changes. LZ4, Brotli and LZO stay unsupported (they have no managed code there).
        /// </summary>
        private static void UseManagedCodecs()
        {
            if (_codecsChecked) return;
            _codecsChecked = true;
            try
            {
                var field = typeof(ParquetReader).Assembly.GetType("Parquet.File.Compressor")?
                    .GetField("_iron", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (field?.GetValue(null) is IronCompress.Iron iron) { iron.ForcePlatform = IronCompress.Platform.Managed; _managedZstd = true; }
                else Log.Info("Parquet: IronCompress instance not found; Zstd-compressed files can't be read");
            }
            catch (Exception ex) { Log.Error("Parquet: switching IronCompress to managed codecs", ex); }
        }

        private static FileStream OpenRead(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);

        private static Dictionary<string, DataField> TopLevelFields(ParquetSchema schema)
        {
            var map = new Dictionary<string, DataField>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in schema.Fields)
                if (f is DataField df && !df.IsArray && !map.ContainsKey(df.Name)) map[df.Name] = df;
            return map;
        }

        /// <summary>
        /// Parquet.Net is async-only. Callers here are on a background thread (or, from the test hook, the UI
        /// thread): running the async call on the thread pool means it never needs the caller's thread to finish.
        /// </summary>
#pragma warning disable VSTHRD002 // deliberate: the work runs on the thread pool, not on the waiting thread
        private static TResult Sync<TResult>(Func<Task<TResult>> call) => Task.Run(call).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

        private static Exception Inner(Exception ex) => ex is AggregateException a && a.InnerException != null ? a.InnerException : ex;

        // ------------------------------------------------------------------ second pass

        public static ImportRows OpenRows(ExcelImport.SheetInfo info, CancellationToken ct) => new ParquetRows(info, ct);

        private sealed class ParquetRows : ImportRows
        {
            private readonly ParquetSet _set;
            private int _file = -1, _group = -1, _row = -1, _rowCount;
            private FileStream _fs;
            private ParquetReader _reader;
            private readonly Array[] _data;

            public ParquetRows(ExcelImport.SheetInfo info, CancellationToken ct) : base(info, ct)
            {
                _set = (ParquetSet)info.Tag;
                _data = new Array[_set.Cols.Count];
            }

            protected override bool ReadRow(object[] values)
            {
                while (_row + 1 >= _rowCount)
                    if (!NextGroup()) return false;
                _row++;
                var part = _set.Files[_file];
                for (int c = 0; c < _set.Cols.Count; c++)
                {
                    var col = _set.Cols[c];
                    values[c] = col.PartitionIndex >= 0 ? part.PartitionValues[col.PartitionIndex]
                              : _data[c] == null ? DBNull.Value
                              : Convert(_data[c].GetValue(_row), col.Type.T);
                }
                return true;
            }

            /// <summary>Load the next row group (of this file or the next one). False after the last file.</summary>
            private bool NextGroup()
            {
                Ct.ThrowIfCancellationRequested();
                while (_reader == null || _group + 1 >= _reader.RowGroupCount)
                {
                    CloseFile();
                    if (++_file >= _set.Files.Count) return false;
                    _fs = OpenRead(_set.Files[_file].Path);
                    _reader = Sync(() => ParquetReader.CreateAsync(_fs, Options(), true, Ct));
                    _group = -1;
                }
                _group++;
                var fields = TopLevelFields(_reader.Schema);
                using (var group = _reader.OpenRowGroupReader(_group))
                {
                    _rowCount = (int)group.RowCount;
                    for (int c = 0; c < _set.Cols.Count; c++)
                    {
                        var col = _set.Cols[c];
                        _data[c] = null;
                        if (col.PartitionIndex >= 0 || !fields.TryGetValue(col.SourceName, out var field)) continue;
                        var data = Sync(() => ParquetDeltaColumns.ReadAsync(_reader, group, _group, field, Ct));
                        if (data.Length != _rowCount)
                            throw new InvalidDataException($"Column \"{col.SourceName}\" in {Path.GetFileName(_set.Files[_file].Path)} has {data.Length:N0} values for {_rowCount:N0} rows.");
                        _data[c] = data;
                    }
                }
                _row = -1;
                return true;
            }

            private void CloseFile()
            {
                for (int c = 0; c < _data.Length; c++) _data[c] = null;
                _reader?.Dispose(); _reader = null;
                _fs?.Dispose(); _fs = null;
                _rowCount = 0; _row = -1;
            }

            protected override void Dispose(bool disposing) { if (disposing) CloseFile(); base.Dispose(disposing); }
        }
    }
}
