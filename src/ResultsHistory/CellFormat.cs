using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Data;
using System.Xml;

namespace ResultsHistory
{
    /// <summary>
    /// How values are shown in the compact grid and in the full-value viewer. The stored value is never changed:
    /// the grid shows a shortened single-line form, copies and the viewer use the full value.
    /// </summary>
    internal static class CellFormat
    {
        /// <summary>Single line, at most Limits.DisplayChars characters (binary: first Limits.BinaryDisplayBytes bytes).</summary>
        public static string Display(ColumnKind kind, string v)
        {
            if (v == null) return "";
            if (kind == ColumnKind.Binary && IsHex(v))
            {
                int keep = 2 + 2 * Limits.BinaryDisplayBytes;
                return v.Length <= keep ? v : v.Substring(0, keep) + $"…  ({ByteCount(v):N0} bytes)";
            }
            bool longer = v.Length > Limits.DisplayChars;
            var s = longer ? v.Substring(0, Limits.DisplayChars) : v;
            if (s.IndexOfAny(LineChars) >= 0) s = s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return longer ? s + "…" : s;
        }

        private static readonly char[] LineChars = { '\r', '\n', '\t' };
        private static readonly char[] BreakChars = { '\r', '\n' };

        /// <summary>True when the grid cannot show the whole value, so the cell is a link to the viewer.</summary>
        public static bool IsLink(ColumnKind kind, string v)
        {
            if (v == null || v.Length == 0) return false;
            if (kind == ColumnKind.Xml || kind == ColumnKind.Json) return v != "NULL";
            if (kind == ColumnKind.Binary && IsHex(v)) return v.Length > 2 + 2 * Limits.BinaryDisplayBytes;
            return v.Length > Limits.DisplayChars || v.IndexOfAny(BreakChars) >= 0;
        }

        /// <summary>Text for a multi-cell copy: line breaks become spaces so each row stays one line when pasted.</summary>
        public static string OneLine(string v) =>
            v == null ? "" : v.IndexOfAny(BreakChars) < 0 ? v : v.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

        public static bool IsHex(string v) => v.Length >= 2 && v[0] == '0' && (v[1] == 'x' || v[1] == 'X');
        public static long ByteCount(string hex) => Math.Max(0, (hex.Length - 2) / 2);

        /// <summary>Text for the viewer: XML and JSON indented, binary as a hex dump. Falls back to the raw value.</summary>
        public static string ForViewer(ColumnKind kind, string v)
        {
            if (v == null) return "";
            try
            {
                switch (kind)
                {
                    case ColumnKind.Xml: return IndentXml(v);
                    case ColumnKind.Json: return IndentJson(v) ?? v;
                    case ColumnKind.Binary: return IsHex(v) ? HexDump(v) : v;
                }
            }
            catch (Exception ex) { Log.Info($"viewer formatting skipped ({ex.GetType().Name}); showing the raw value"); }
            return v;
        }

        private static string IndentXml(string xml)
        {
            var rs = new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
            var ws = new XmlWriterSettings { ConformanceLevel = ConformanceLevel.Fragment, Indent = true, IndentChars = "  ", OmitXmlDeclaration = true, NewLineChars = "\r\n" };
            var sb = new StringBuilder(xml.Length + xml.Length / 4);
            using (var r = XmlReader.Create(new StringReader(xml), rs))
            using (var w = XmlWriter.Create(sb, ws))
                w.WriteNode(r, true);
            return sb.ToString();
        }

        /// <summary>Indents JSON without parsing numbers or rebuilding it; null if it does not look like JSON.</summary>
        internal static string IndentJson(string json)
        {
            var t = json.Trim();
            if (t.Length == 0 || (t[0] != '{' && t[0] != '[')) return null;
            var sb = new StringBuilder(t.Length + t.Length / 4);
            int depth = 0; bool inString = false, escaped = false;
            for (int i = 0; i < t.Length; i++)
            {
                char ch = t[i];
                if (inString)
                {
                    sb.Append(ch);
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                switch (ch)
                {
                    case '"': inString = true; sb.Append(ch); break;
                    case '{': case '[':
                        int j = i + 1; while (j < t.Length && char.IsWhiteSpace(t[j])) j++;
                        if (j < t.Length && (t[j] == '}' || t[j] == ']')) { sb.Append(ch).Append(t[j]); i = j; break; }
                        sb.Append(ch); depth++; NewLine(sb, depth); break;
                    case '}': case ']':
                        depth--; if (depth < 0) return null;
                        NewLine(sb, depth); sb.Append(ch); break;
                    case ',': sb.Append(ch); NewLine(sb, depth); break;
                    case ':': sb.Append(": "); break;
                    default: if (!char.IsWhiteSpace(ch)) sb.Append(ch); break;
                }
            }
            return depth == 0 && !inString ? sb.ToString() : null;
        }

        private static void NewLine(StringBuilder sb, int depth) => sb.Append("\r\n").Append(' ', depth * 2);

        /// <summary>"0x..." as offset / 16 hex bytes / ASCII lines.</summary>
        internal static string HexDump(string hex)
        {
            long n = ByteCount(hex);
            var sb = new StringBuilder((int)Math.Min(int.MaxValue / 2, n * 5));
            var ascii = new StringBuilder(16);
            for (long i = 0; i < n; i++)
            {
                if (i % 16 == 0)
                {
                    if (i > 0) { sb.Append("  ").Append(ascii).Append("\r\n"); ascii.Clear(); }
                    sb.Append(i.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");
                }
                int b = int.Parse(hex.Substring(2 + (int)i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append(i % 16 == 7 ? "  " : " ");
                ascii.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            if (n > 0)
            {
                int k = (int)((n - 1) % 16) + 1;                 // bytes on the last line
                int width = k * 3 + (k >= 8 ? 1 : 0);            // a full line is 16*3+1 = 49
                sb.Append(' ', 49 - width).Append("  ").Append(ascii);
            }
            return sb.ToString();
        }
    }

    /// <summary>Grid cell text (compact single line).</summary>
    internal sealed class CellDisplayConverter : IValueConverter
    {
        private readonly ColumnKind _kind;
        public CellDisplayConverter(ColumnKind kind) { _kind = kind; }
        public object Convert(object value, Type t, object p, CultureInfo c) { try { return CellFormat.Display(_kind, value as string); } catch { return value; } }
        public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
    }

    /// <summary>Boxed true when the cell should look like a link to the full-value viewer.</summary>
    internal sealed class CellLinkConverter : IValueConverter
    {
        private static readonly object True = true, False = false;
        private readonly ColumnKind _kind;
        public CellLinkConverter(ColumnKind kind) { _kind = kind; }
        public object Convert(object value, Type t, object p, CultureInfo c) { try { return CellFormat.IsLink(_kind, value as string) ? True : False; } catch { return False; } }
        public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
    }
}
