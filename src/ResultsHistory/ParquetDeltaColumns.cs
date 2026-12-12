using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Parquet;
using Parquet.Schema;
using Meta = Parquet.Meta;

namespace ResultsHistory
{
    /// <summary>
    /// Parquet.Net 5.4.0 can't decode DELTA_BINARY_PACKED pages into dates, timestamps, times or decimals ("element
    /// type System.DateTime is not supported in DELTA_BINARY_PACKED"). It does decode them into plain integers. So
    /// for a column chunk that uses that encoding and holds one of those types, the stored integers are read
    /// through a plain int32/int64 field and turned into values here, the way the Parquet spec defines them. Every
    /// other column is read by Parquet.Net as before. Public API only; no reflection.
    /// </summary>
    internal static class ParquetDeltaColumns
    {
        /// <summary>The column chunk's values, as Parquet.Net would give them if it could decode them.</summary>
        public static async Task<Array> ReadAsync(ParquetReader reader, ParquetRowGroupReader group, int groupIndex, DataField field, CancellationToken ct)
        {
            if (!(Need(reader, groupIndex, field) is Meta.SchemaElement e))
                return (await group.ReadColumnAsync(field, ct).ConfigureAwait(false)).Data;

            var raw = new DataField(field.Name, e.Type == Meta.Type.INT32 ? typeof(int) : typeof(long), field.IsNullable);
            new ParquetSchema(raw);   // Parquet.Net reads only a field that belongs to a schema
            var data = (await group.ReadColumnAsync(raw, ct).ConfigureAwait(false)).Data;
            return Convert(data, e, field);
        }

        /// <summary>The column's footer entry when it needs reading here, else null.</summary>
        private static Meta.SchemaElement Need(ParquetReader reader, int groupIndex, DataField field)
        {
            var clr = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
            if (clr != typeof(DateTime) && clr != typeof(TimeSpan) && clr != typeof(decimal)) return null;
            var meta = reader.Metadata;
            if (meta?.RowGroups == null || groupIndex >= meta.RowGroups.Count) return null;
            var chunk = meta.RowGroups[groupIndex].Columns?.FirstOrDefault(c => c.MetaData?.PathInSchema != null
                            && c.MetaData.PathInSchema.Count == 1 && c.MetaData.PathInSchema[0] == field.Name);
            if (chunk?.MetaData?.Encodings == null || !chunk.MetaData.Encodings.Contains(Meta.Encoding.DELTA_BINARY_PACKED)) return null;
            // Top level only (the import reads nothing else): the element after the root with this name.
            var e = meta.Schema.Skip(1).FirstOrDefault(x => x.Name == field.Name && (x.NumChildren ?? 0) == 0);
            return e != null && (e.Type == Meta.Type.INT32 || e.Type == Meta.Type.INT64) ? e : null;
        }

        private static readonly long EpochTicks = new DateTime(1970, 1, 1).Ticks;

        private static Array Convert(Array data, Meta.SchemaElement e, DataField field)
        {
            var lt = e.LogicalType;
            var clr = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
            Func<long, object> one;
            if (clr == typeof(decimal))
            {
                int scale = lt?.DECIMAL?.Scale ?? e.Scale ?? (field as DecimalDataField)?.Scale ?? 0;
                if (scale < 0 || scale > 28) throw Unsupported(field, $"decimal scale {scale}");
                one = v => Decimal(v, scale);
            }
            else if (clr == typeof(TimeSpan))
            {
                long ticksPer = Unit(lt?.TIME?.Unit) ?? (e.ConvertedType == Meta.ConvertedType.TIME_MILLIS ? TimeSpan.TicksPerMillisecond
                                                     : e.ConvertedType == Meta.ConvertedType.TIME_MICROS ? 10 : 0);
                if (ticksPer == 0) throw Unsupported(field, "time without a unit");
                one = v => new TimeSpan(Ticks(v, ticksPer));
            }
            else if (lt?.DATE != null || e.ConvertedType == Meta.ConvertedType.DATE
                     || (field is DateTimeDataField d && d.DateTimeFormat == DateTimeFormat.Date))
            {
                one = v => new DateTime(EpochTicks + checked(v * TimeSpan.TicksPerDay), DateTimeKind.Utc);   // Kind as Parquet.Net gives it
            }
            else
            {
                long ticksPer = Unit(lt?.TIMESTAMP?.Unit) ?? (e.ConvertedType == Meta.ConvertedType.TIMESTAMP_MILLIS ? TimeSpan.TicksPerMillisecond
                                                          : e.ConvertedType == Meta.ConvertedType.TIMESTAMP_MICROS ? 10 : 0);
                if (ticksPer == 0) throw Unsupported(field, "timestamp without a unit");
                var kind = lt?.TIMESTAMP?.IsAdjustedToUTC == true || (lt?.TIMESTAMP == null && e.ConvertedType != null) ? DateTimeKind.Utc : DateTimeKind.Local;   // Kind as Parquet.Net gives it (the clock value is not shifted)
                one = v => new DateTime(EpochTicks + Ticks(v, ticksPer), kind);
            }

            var result = Array.CreateInstance(field.IsNullable ? typeof(Nullable<>).MakeGenericType(clr) : clr, data.Length);
            try
            {
                for (int i = 0; i < data.Length; i++)
                {
                    object v = data.GetValue(i);
                    if (v != null) result.SetValue(one(System.Convert.ToInt64(v)), i);
                }
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException || ex is OverflowException) { throw Unsupported(field, "a value outside the range .NET can hold"); }
            return result;
        }

        /// <summary>Ticks (100 ns) per unit: 10,000 for ms, 10 for µs, -100 for ns (divide by 100). Null if no unit.</summary>
        private static long? Unit(Meta.TimeUnit u) =>
            u == null ? (long?)null : u.MILLIS != null ? TimeSpan.TicksPerMillisecond : u.MICROS != null ? 10 : u.NANOS != null ? -100 : (long?)null;

        /// <summary>
        /// A count of units as ticks. Nanoseconds are cut to the 100 ns .NET (and datetime2(7)) holds, toward zero as
        /// Parquet.Net does, so a file loads the same whichever encoding it was written with.
        /// </summary>
        private static long Ticks(long v, long ticksPer) => ticksPer > 0 ? checked(v * ticksPer) : v / 100;

        private static decimal Decimal(long unscaled, int scale)
        {
            bool negative = unscaled < 0;
            ulong mag = negative ? (ulong)(-(unscaled + 1)) + 1 : (ulong)unscaled;
            return new decimal((int)(uint)mag, (int)(uint)(mag >> 32), 0, negative, (byte)scale);
        }

        private static NotSupportedException Unsupported(DataField field, string what) =>
            new NotSupportedException($"Column \"{field.Name}\" is stored with DELTA_BINARY_PACKED and holds {what}, which can't be read here.");
    }
}
