using System;
using System.Text;

namespace StrmGuard.Core
{
    /// <summary>
    /// 拼音首字母排序（0.1.25）。
    ///
    /// Emby 里中文标题按 Unicode 码位排序，等于乱序；这里把条目首字的拼音首字母拿出来，
    /// 拼成 <c>"A 阿凡达"</c> 这样的 SortName，客户端按 SortName 排就变成 A→Z 的拼音序。
    ///
    /// 实现不查表、不联网：GB2312 一级汉字（3755 个常用字）本身就是按拼音顺序编码的，
    /// 只要知道每个声母第一个字的区位码，就能用「落在哪个区间」反推首字母。
    /// 生僻字 / 日文假名 / 符号拿不到首字母，直接返回 null，由调用方保持原样。
    /// </summary>
    public static class PinyinSort
    {
        private static readonly object Sync = new object();
        private static bool _providerReady;

        /// <summary>一级汉字各声母第一个字的区位码（GB2312 顺序：啊 芭 擦 搭 蛾 发 噶 哈 击 喀 垃 妈 拿 哦 啪 期 然 撒 塌 挖 昔 压 匝）。</summary>
        private static readonly int[] Bounds =
        {
            0xB0A1, 0xB0C5, 0xB2C1, 0xB4EE, 0xB6EA, 0xB7A2, 0xB8C1, 0xB9FE,
            0xBBF7, 0xBFA6, 0xC0AC, 0xC2E8, 0xC4C3, 0xC5B6, 0xC5BE, 0xC6DA,
            0xC8BB, 0xC8F6, 0xCBFA, 0xCDDA, 0xCEF4, 0xD1B9, 0xD4D1
        };

        /// <summary>与 <see cref="Bounds"/> 一一对应；没有 I / U / V。</summary>
        private const string Letters = "ABCDEFGHJKLMNOPQRSTWXYZ";

        /// <summary>一级汉字区的结束位置（匝 之后是二级汉字，不再有拼音序）。</summary>
        private const int ZoneEnd = 0xD7F9;

        /// <summary>单字的拼音首字母；拿不到返回 null。</summary>
        public static string FirstLetter(char c)
        {
            if (c >= 'a' && c <= 'z')
            {
                return char.ToUpperInvariant(c).ToString();
            }

            if (c >= 'A' && c <= 'Z')
            {
                return c.ToString();
            }

            if (c >= '0' && c <= '9')
            {
                return c.ToString();
            }

            var code = GbCode(c);
            if (code <= 0 || code < Bounds[0] || code >= ZoneEnd)
            {
                return null;
            }

            for (var i = Bounds.Length - 1; i >= 0; i--)
            {
                if (code >= Bounds[i])
                {
                    return Letters[i].ToString();
                }
            }

            return null;
        }

        /// <summary>标题的首字母：跳过空格和符号，取第一个能识别的字符。</summary>
        public static string LetterOf(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            foreach (var ch in title.Trim())
            {
                if (ch == ' ' || ch == '\t')
                {
                    continue;
                }

                var letter = FirstLetter(ch);
                if (letter != null)
                {
                    return letter;
                }
            }

            return null;
        }

        /// <summary>生成 SortName：<c>"A 阿凡达"</c>。拿不到首字母返回 null（保持 Emby 原值）。</summary>
        public static string BuildSortName(string name)
        {
            var letter = LetterOf(name);
            if (string.IsNullOrEmpty(letter))
            {
                return null;
            }

            return letter + " " + name.Trim();
        }

        /// <summary>字符的 GB2312 区位码（高字节 * 256 + 低字节）；非双字节字符返回 0。</summary>
        private static int GbCode(char c)
        {
            var encoding = GetGb2312();
            if (encoding == null)
            {
                return 0;
            }

            try
            {
                var bytes = encoding.GetBytes(new[] { c });
                if (bytes.Length != 2)
                {
                    return 0;
                }

                return (bytes[0] << 8) | bytes[1];
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static Encoding GetGb2312()
        {
            if (!_providerReady)
            {
                lock (Sync)
                {
                    if (!_providerReady)
                    {
                        try
                        {
                            // .NET Core / .NET 8 默认不带 GB2312，需要注册代码页提供程序；
                            // Emby 4.9 与 4.10 都是 .NET 8，走这一条。
                            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                        }
                        catch (Exception)
                        {
                            // 已经注册过，或该平台自带 GB2312
                        }

                        _providerReady = true;
                    }
                }
            }

            try
            {
                return Encoding.GetEncoding(936);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
