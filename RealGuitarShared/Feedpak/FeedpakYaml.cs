using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace YARG.Core.Chart.RealGuitar.Feedpak
{
    /// <summary>
    /// A small YAML reader for feedpak manifests: block maps and lists (by indentation), "- " list items,
    /// inline [a, b] lists and {a: b} maps, quoted and plain scalars, comments. Block scalars (| and >) are
    /// read as text. Values come back as Dictionary&lt;string, object?&gt;, List&lt;object?&gt; or string.
    /// </summary>
    public static class FeedpakYaml
    {
        private sealed class Line
        {
            public int Indent;
            public string Text = string.Empty; // without indentation and comment
        }

        public static object? Parse(string yaml)
        {
            var lines = new List<Line>();
            foreach (var raw in yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.TrimStart().StartsWith("---") || raw.TrimStart().StartsWith("..."))
                {
                    if (raw.Trim() == "---" || raw.Trim() == "...") continue;
                }
                string text = StripComment(raw).TrimEnd();
                if (text.Trim().Length == 0)
                {
                    lines.Add(new Line { Indent = -1, Text = string.Empty }); // kept for block scalars
                    continue;
                }
                int indent = 0;
                while (indent < text.Length && text[indent] == ' ') indent++;
                lines.Add(new Line { Indent = indent, Text = text.Substring(indent) });
            }

            int i = 0;
            SkipBlank(lines, ref i);
            if (i >= lines.Count) return null;
            return ParseBlock(lines, ref i, lines[i].Indent);
        }

        private static void SkipBlank(List<Line> lines, ref int i)
        {
            while (i < lines.Count && lines[i].Indent < 0) i++;
        }

        private static object? ParseBlock(List<Line> lines, ref int i, int indent)
        {
            SkipBlank(lines, ref i);
            if (i >= lines.Count) return null;
            return IsListItem(lines[i].Text) ? ParseList(lines, ref i, indent) : ParseMap(lines, ref i, indent);
        }

        private static bool IsListItem(string text) => text == "-" || text.StartsWith("- ");

        private static List<object?> ParseList(List<Line> lines, ref int i, int indent)
        {
            var list = new List<object?>();
            while (true)
            {
                SkipBlank(lines, ref i);
                if (i >= lines.Count || lines[i].Indent != indent || !IsListItem(lines[i].Text)) break;

                string rest = lines[i].Text.Length > 1 ? lines[i].Text.Substring(2).TrimStart() : string.Empty;
                int itemIndent = indent + (lines[i].Text.Length - rest.Length);
                if (rest.Length == 0)
                {
                    i++;
                    SkipBlank(lines, ref i);
                    list.Add(i < lines.Count && lines[i].Indent > indent ? ParseBlock(lines, ref i, lines[i].Indent) : null);
                }
                else if (FindKeySeparator(rest) >= 0 && !rest.StartsWith("[") && !rest.StartsWith("{"))
                {
                    // "- key: value" starts a map whose other keys sit under "key"
                    lines[i] = new Line { Indent = itemIndent, Text = rest };
                    list.Add(ParseMap(lines, ref i, itemIndent));
                }
                else if (IsListItem(rest))
                {
                    lines[i] = new Line { Indent = itemIndent, Text = rest };
                    list.Add(ParseList(lines, ref i, itemIndent));
                }
                else
                {
                    list.Add(ParseScalar(rest));
                    i++;
                }
            }
            return list;
        }

        private static Dictionary<string, object?> ParseMap(List<Line> lines, ref int i, int indent)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (true)
            {
                SkipBlank(lines, ref i);
                if (i >= lines.Count || lines[i].Indent != indent || IsListItem(lines[i].Text)) break;

                string text = lines[i].Text;
                int sep = FindKeySeparator(text);
                if (sep < 0) { i++; continue; } // not a key: skip
                string key = Unquote(text.Substring(0, sep).Trim());
                string value = text.Substring(sep + 1).Trim();
                i++;

                if (value.Length == 0)
                {
                    SkipBlank(lines, ref i);
                    if (i < lines.Count && (lines[i].Indent > indent || (lines[i].Indent == indent && IsListItem(lines[i].Text))))
                        map[key] = ParseBlock(lines, ref i, lines[i].Indent);
                    else
                        map[key] = null;
                }
                else if (value.StartsWith("|") || value.StartsWith(">"))
                {
                    map[key] = ReadBlockScalar(lines, ref i, indent, value[0] == '>');
                }
                else
                {
                    map[key] = ParseScalar(value);
                }
            }
            return map;
        }

        private static string ReadBlockScalar(List<Line> lines, ref int i, int indent, bool folded)
        {
            var sb = new StringBuilder();
            while (i < lines.Count && (lines[i].Indent < 0 || lines[i].Indent > indent))
            {
                if (sb.Length > 0) sb.Append(folded ? ' ' : '\n');
                sb.Append(lines[i].Text);
                i++;
            }
            return sb.ToString();
        }

        /// <summary>The ':' ending a key (followed by a space or the end), outside quotes and brackets.</summary>
        private static int FindKeySeparator(string text)
        {
            char quote = '\0';
            int depth = 0;
            for (int k = 0; k < text.Length; k++)
            {
                char c = text[k];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    continue;
                }
                if (c == '"' || c == '\'') { if (k == 0 || text[k - 1] == ' ') quote = c; continue; }
                if (c == '[' || c == '{') depth++;
                else if (c == ']' || c == '}') depth--;
                else if (c == ':' && depth == 0 && (k + 1 == text.Length || text[k + 1] == ' ')) return k;
            }
            return -1;
        }

        private static string StripComment(string line)
        {
            char quote = '\0';
            for (int k = 0; k < line.Length; k++)
            {
                char c = line[k];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    continue;
                }
                if ((c == '"' || c == '\'') && (k == 0 || " :[{,-".IndexOf(line[k - 1]) >= 0)) quote = c;
                else if (c == '#' && (k == 0 || line[k - 1] == ' ' || line[k - 1] == '\t')) return line.Substring(0, k);
            }
            return line;
        }

        private static object? ParseScalar(string value)
        {
            value = value.Trim();
            if (value.StartsWith("["))
            {
                int pos = 0;
                return ParseFlow(value, ref pos);
            }
            if (value.StartsWith("{"))
            {
                int pos = 0;
                return ParseFlow(value, ref pos);
            }
            if (value == "~" || value == "null" || value == "Null" || value == "NULL") return null;
            return Unquote(value);
        }

        private static object? ParseFlow(string s, ref int pos)
        {
            SkipSpaces(s, ref pos);
            if (pos >= s.Length) return null;
            if (s[pos] == '[')
            {
                pos++;
                var list = new List<object?>();
                while (true)
                {
                    SkipSpaces(s, ref pos);
                    if (pos >= s.Length) break;
                    if (s[pos] == ']') { pos++; break; }
                    list.Add(ParseFlow(s, ref pos));
                    SkipSpaces(s, ref pos);
                    if (pos < s.Length && s[pos] == ',') pos++;
                }
                return list;
            }
            if (s[pos] == '{')
            {
                pos++;
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                while (true)
                {
                    SkipSpaces(s, ref pos);
                    if (pos >= s.Length) break;
                    if (s[pos] == '}') { pos++; break; }
                    string key = Unquote(ReadFlowToken(s, ref pos, ":,}").Trim());
                    object? value = null;
                    if (pos < s.Length && s[pos] == ':')
                    {
                        pos++;
                        value = ParseFlow(s, ref pos);
                    }
                    map[key] = value;
                    SkipSpaces(s, ref pos);
                    if (pos < s.Length && s[pos] == ',') pos++;
                }
                return map;
            }
            string token = ReadFlowToken(s, ref pos, ",]}").Trim();
            return token == "null" || token == "~" ? null : Unquote(token);
        }

        private static string ReadFlowToken(string s, ref int pos, string stops)
        {
            int start = pos;
            if (pos < s.Length && (s[pos] == '"' || s[pos] == '\''))
            {
                char q = s[pos++];
                while (pos < s.Length && s[pos] != q) { if (s[pos] == '\\' && q == '"') pos++; pos++; }
                pos = Math.Min(pos + 1, s.Length);
                return s.Substring(start, pos - start);
            }
            while (pos < s.Length && stops.IndexOf(s[pos]) < 0) pos++;
            return s.Substring(start, pos - start);
        }

        private static void SkipSpaces(string s, ref int pos)
        {
            while (pos < s.Length && (s[pos] == ' ' || s[pos] == '\t')) pos++;
        }

        private static string Unquote(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                var sb = new StringBuilder();
                for (int k = 1; k < value.Length - 1; k++)
                {
                    char c = value[k];
                    if (c == '\\' && k + 1 < value.Length - 1)
                    {
                        char n = value[++k];
                        sb.Append(n switch { 'n' => '\n', 't' => '\t', '"' => '"', '\\' => '\\', _ => n });
                    }
                    else sb.Append(c);
                }
                return sb.ToString();
            }
            if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
                return value.Substring(1, value.Length - 2).Replace("''", "'");
            return value;
        }

        // ---- Typed access -----------------------------------------------------------------------

        public static string GetString(Dictionary<string, object?> map, string key, string fallback = "") =>
            map.TryGetValue(key, out var v) && v is string s ? s : fallback;

        public static double GetDouble(Dictionary<string, object?> map, string key, double fallback = 0) =>
            map.TryGetValue(key, out var v) && v is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : fallback;

        public static List<object?> GetList(Dictionary<string, object?> map, string key) =>
            map.TryGetValue(key, out var v) && v is List<object?> list ? list : new List<object?>();

        public static int[]? GetIntArray(Dictionary<string, object?> map, string key)
        {
            if (!map.TryGetValue(key, out var v) || v is not List<object?> list) return null;
            var result = new int[list.Count];
            for (int k = 0; k < list.Count; k++)
            {
                if (list[k] is not string s || !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return null;
                result[k] = (int) Math.Round(d);
            }
            return result;
        }
    }
}
