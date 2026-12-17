using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace StrmGuard.Core
{
    /// <summary>
    /// 极简 JSON 解析器（只为读 ffprobe 的 -print_format json 输出）。
    ///
    /// 为什么不用 Newtonsoft：插件在 Emby 的独立插件上下文里加载，
    /// 实测 `Could not load file or assembly 'Newtonsoft.Json, Version=13.0.0.0'` ——
    /// 服务端自带的副本对插件上下文不可见；把 Newtonsoft 打进插件又会和宿主抢类型。
    /// ffprobe 的 JSON 结构简单且是我们自己限定字段，自带 200 行解析器最稳。
    /// </summary>
    public static class JsonLite
    {
        public static object Parse(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var index = 0;
            SkipWhitespace(text, ref index);
            var value = ParseValue(text, ref index);
            return value;
        }

        public static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        public static List<object> AsArray(object value)
        {
            return value as List<object>;
        }

        public static object Get(object obj, string key)
        {
            var dict = obj as Dictionary<string, object>;
            if (dict == null)
            {
                return null;
            }

            object value;
            return dict.TryGetValue(key, out value) ? value : null;
        }

        public static Dictionary<string, object> GetObject(object obj, string key)
        {
            return Get(obj, key) as Dictionary<string, object>;
        }

        public static List<object> GetArray(object obj, string key)
        {
            return Get(obj, key) as List<object>;
        }

        public static string GetString(object obj, string key)
        {
            var value = Get(obj, key);
            if (value == null)
            {
                return null;
            }

            var s = value as string;
            if (s != null)
            {
                return s;
            }

            var d = value as double?;
            if (d.HasValue)
            {
                return d.Value.ToString(CultureInfo.InvariantCulture);
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public static double? GetDouble(object obj, string key)
        {
            return ToDouble(Get(obj, key));
        }

        public static int? GetInt(object obj, string key)
        {
            var d = ToDouble(Get(obj, key));
            if (!d.HasValue || double.IsNaN(d.Value) || double.IsInfinity(d.Value))
            {
                return null;
            }

            if (d.Value > int.MaxValue || d.Value < int.MinValue)
            {
                return null;
            }

            return (int)Math.Round(d.Value);
        }

        public static long? GetLong(object obj, string key)
        {
            var d = ToDouble(Get(obj, key));
            if (!d.HasValue || double.IsNaN(d.Value) || double.IsInfinity(d.Value))
            {
                return null;
            }

            if (d.Value > long.MaxValue || d.Value < long.MinValue)
            {
                return null;
            }

            return (long)Math.Round(d.Value);
        }

        private static double? ToDouble(object value)
        {
            if (value == null)
            {
                return null;
            }

            var d = value as double?;
            if (d.HasValue)
            {
                return d.Value;
            }

            var s = value as string;
            if (s != null)
            {
                double parsed;
                if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out parsed))
                {
                    return parsed;
                }
            }

            return null;
        }

        private static object ParseValue(string text, ref int index)
        {
            SkipWhitespace(text, ref index);
            if (index >= text.Length)
            {
                return null;
            }

            var c = text[index];
            switch (c)
            {
                case '{':
                    return ParseObject(text, ref index);
                case '[':
                    return ParseArray(text, ref index);
                case '"':
                    return ParseString(text, ref index);
                case 't':
                    index += 4;
                    return true;
                case 'f':
                    index += 5;
                    return false;
                case 'n':
                    index += 4;
                    return null;
                default:
                    return ParseNumber(text, ref index);
            }
        }

        private static Dictionary<string, object> ParseObject(string text, ref int index)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            index++; // {
            SkipWhitespace(text, ref index);

            while (index < text.Length)
            {
                if (text[index] == '}')
                {
                    index++;
                    return result;
                }

                SkipWhitespace(text, ref index);
                if (index >= text.Length || text[index] != '"')
                {
                    index++;
                    continue;
                }

                var key = ParseString(text, ref index);
                SkipWhitespace(text, ref index);
                if (index < text.Length && text[index] == ':')
                {
                    index++;
                }

                var value = ParseValue(text, ref index);
                result[key] = value;
                SkipWhitespace(text, ref index);

                if (index < text.Length && text[index] == ',')
                {
                    index++;
                }
            }

            return result;
        }

        private static List<object> ParseArray(string text, ref int index)
        {
            var result = new List<object>();
            index++; // [
            SkipWhitespace(text, ref index);

            while (index < text.Length)
            {
                if (text[index] == ']')
                {
                    index++;
                    return result;
                }

                result.Add(ParseValue(text, ref index));
                SkipWhitespace(text, ref index);

                if (index < text.Length && text[index] == ',')
                {
                    index++;
                    SkipWhitespace(text, ref index);
                }
            }

            return result;
        }

        private static string ParseString(string text, ref int index)
        {
            if (index < text.Length && text[index] == '"')
            {
                index++;
            }

            var sb = new StringBuilder();
            while (index < text.Length)
            {
                var c = text[index++];
                if (c == '"')
                {
                    break;
                }

                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }

                if (index >= text.Length)
                {
                    break;
                }

                var esc = text[index++];
                switch (esc)
                {
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 'r':
                        sb.Append('\r');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case 'b':
                        sb.Append('\b');
                        break;
                    case 'f':
                        sb.Append('\f');
                        break;
                    case 'u':
                        if (index + 4 <= text.Length)
                        {
                            int code;
                            if (int.TryParse(text.Substring(index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            {
                                sb.Append((char)code);
                            }

                            index += 4;
                        }

                        break;
                    default:
                        sb.Append(esc);
                        break;
                }
            }

            return sb.ToString();
        }

        private static object ParseNumber(string text, ref int index)
        {
            var start = index;
            while (index < text.Length)
            {
                var c = text[index];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                {
                    index++;
                    continue;
                }

                break;
            }

            if (index == start)
            {
                index++;
                return null;
            }

            double value;
            if (double.TryParse(text.Substring(start, index - start), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
            {
                return value;
            }

            return null;
        }

        private static void SkipWhitespace(string text, ref int index)
        {
            while (index < text.Length)
            {
                var c = text[index];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    index++;
                    continue;
                }

                break;
            }
        }
    }
}
