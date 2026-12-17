using System;
using System.IO;
using System.Text;

namespace StrmGuard.Subtitles
{
    /// <summary>
    /// 字幕编码处理：网上下的中文字幕大量是 GBK/GB18030，直接丢给 Emby 会乱码。
    /// 这里做"探测 → 统一转 UTF-8"，并把扩展名修正成 .srt/.ass。
    /// </summary>
    public static class SubtitleText
    {
        static SubtitleText()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch (Exception)
            {
                // 注册失败就只支持 UTF-8
            }
        }

        public static string Decode(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return "";
            }

            // BOM 优先
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }

            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            }

            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
            }

            // 严格 UTF-8 校验：能过就是 UTF-8
            try
            {
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(data);
            }
            catch (Exception)
            {
            }

            try
            {
                var gb = Encoding.GetEncoding("GB18030");
                return gb.GetString(data);
            }
            catch (Exception)
            {
            }

            return Encoding.UTF8.GetString(data);
        }

        public static byte[] EncodeUtf8(string text)
        {
            return new UTF8Encoding(false).GetBytes(text ?? "");
        }

        public static bool LooksLikeSubtitle(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var head = text.Length > 4000 ? text.Substring(0, 4000) : text;
            return head.Contains("-->") || head.Contains("[Script Info]") || head.Contains("Dialogue:");
        }

        public static string PickExtension(string text, string fallbackFileName)
        {
            if (!string.IsNullOrWhiteSpace(text) && text.Contains("[Script Info]"))
            {
                return ".ass";
            }

            if (!string.IsNullOrWhiteSpace(fallbackFileName))
            {
                var ext = Path.GetExtension(fallbackFileName);
                if (!string.IsNullOrEmpty(ext) &&
                    (ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".ssa", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".srt", StringComparison.OrdinalIgnoreCase)))
                {
                    return ext.ToLowerInvariant();
                }
            }

            return ".srt";
        }

        /// <summary>Emby 认 <文件名>.<语言>.srt 这种外部字幕命名。</summary>
        public static string NormalizeLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language))
            {
                return "zh";
            }

            var value = language.Trim().ToLowerInvariant();
            if (value.StartsWith("zh"))
            {
                return "zh";
            }

            if (value.StartsWith("en"))
            {
                return "en";
            }

            var dash = value.IndexOf('-');
            return dash > 0 ? value.Substring(0, dash) : value;
        }
    }
}
