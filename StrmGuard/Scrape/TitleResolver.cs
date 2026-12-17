using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace StrmGuard.Scrape
{
    /// <summary>一个可用于搜索 TMDB 的候选（带来源，便于日志里看清到底是哪一级命中的）。</summary>
    public sealed class TitleCandidate
    {
        public string Title { get; set; }
        public int? Year { get; set; }
        public int? TmdbId { get; set; }
        public string Source { get; set; }

        public override string ToString()
        {
            return string.Format("{0}（{1}{2}）", Title, Source, TmdbId.HasValue ? ", tmdb=" + TmdbId : "");
        }
    }

    /// <summary>
    /// 条目名解析的唯一入口（0.1.21）。
    ///
    /// 为什么需要它：strm 库里的文件名经常不可用 —— 例如 <c>[01].strm</c>、<c>[4K].strm</c>、<c>138_4K.strm</c>，
    /// Emby 直接把方括号内容当标题，于是条目叫 <c>[01</c>、<c>[4K]</c>，拿这种名字去搜 TMDB 永远是 0 命中。
    /// 真实片名其实在**父目录**上（<c>…/D斗破苍穹🔥/56-150/138_4K.strm</c>）。
    ///
    /// 规则：
    ///   1. 先看文件名，解析出的标题「可用」才采纳；
    ///   2. 不可用就逐级向上回退父目录（最多 4 级），每级都做同样的解析与清洗；
    ///   3. 任何一级（文件名或目录名）里如果写了 TMDB id（<c>{tmdb-123}</c> / <c>[tmdbid=123]</c> / <c>tmdb-123</c>），
    ///      直接把这个 id 作为最高优先级候选，省掉搜索、也不会挂错片；
    ///   4. 每个候选再派生「去尾部年份 / 去括号补充 / 去单字母前缀 / 去 emoji」的变体。
    /// </summary>
    public static class TitleResolver
    {
        /// <summary>父目录最多向上回退几级（够覆盖 合集/季/清晰度 这些中间层）。</summary>
        private const int MaxParentLevels = 4;

        /// <summary>单条目最多产出多少个候选标题（控制 TMDB 请求数）。</summary>
        private const int MaxCandidates = 8;

        private static readonly Regex TmdbIdPattern = new Regex(
            @"(?i)(?:[\{\[\(]|\b)tmdb(?:id)?\b\s*[-_=: ]?\s*(\d{2,9})",
            RegexOptions.Compiled);

        private static readonly Regex PlexIdPattern = new Regex(
            @"(?i)[\{\[]\s*(?:tmdb|imdb|tvdb)[-=](\d{2,9})\s*[\}\]]",
            RegexOptions.Compiled);

        private static readonly Regex EmojiPattern = new Regex(
            @"[\p{Cs}\p{So}\p{Sk}\uFE0F\u200D\u2B00-\u2BFF]",
            RegexOptions.Compiled);

        private static readonly Regex PureNumber = new Regex(@"^[\d\s\.\-_]+$", RegexOptions.Compiled);

        private static readonly Regex OnlyNoise = new Regex(
            @"^(?i:4k|8k|uhd|2160p|1080p|1080i|720p|576p|480p|hdr|sdr|dv|hevc|avc|x26[45]|h26[45]|web|webdl|web-dl|bluray|remux|bd|dvd|hd|sd|fhd|uhd|season|s\d{1,2}|specials?|extras?|合集|合集整理|更新|每日更新|系列|其他|前面集数汇总)$",
            RegexOptions.Compiled);

        private static readonly Regex SeasonNoise = new Regex(
            @"(?i)^(season|s)\s*\d{1,2}$|^第\s*\d{1,2}\s*季$",
            RegexOptions.Compiled);

        /// <summary>
        /// 从路径（文件名 + 各级父目录）解析候选标题。
        /// 返回顺序即尝试顺序；带 TmdbId 的候选永远排在最前。
        /// </summary>
        public static List<TitleCandidate> Resolve(string strmPath)
        {
            var list = new List<TitleCandidate>();
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                return list;
            }

            var segments = new List<KeyValuePair<string, string>>();

            string fileName;
            try
            {
                fileName = Path.GetFileName(strmPath);
            }
            catch (Exception)
            {
                fileName = strmPath;
            }

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                segments.Add(new KeyValuePair<string, string>(fileName, "文件名"));
            }

            // ── 逐级父目录：只取路径里真实存在的片段，避免把容器前缀（/data、/mnt）当片名
            try
            {
                var dir = Path.GetDirectoryName(strmPath);
                var level = 1;
                while (!string.IsNullOrWhiteSpace(dir) && level <= MaxParentLevels)
                {
                    var leaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(leaf))
                    {
                        segments.Add(new KeyValuePair<string, string>(leaf, "目录" + level));
                        level++;
                    }

                    var parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, dir, StringComparison.Ordinal))
                    {
                        break;
                    }

                    dir = parent;
                }
            }
            catch (Exception)
            {
            }

            // ── TMDB id 优先：任何一级写了 id 就直接用，不猜名字
            foreach (var seg in segments)
            {
                var id = ExtractTmdbId(seg.Key);
                if (id.HasValue)
                {
                    list.Add(new TitleCandidate { Title = "", TmdbId = id, Source = seg.Value + "·tmdb-id" });
                    break;
                }
            }

            foreach (var seg in segments)
            {
                foreach (var candidate in Variants(seg.Key, seg.Value))
                {
                    if (list.Count >= MaxCandidates)
                    {
                        return list;
                    }

                    if (list.Any(c => string.Equals(c.Title, candidate.Title, StringComparison.OrdinalIgnoreCase) &&
                                      c.TmdbId == candidate.TmdbId))
                    {
                        continue;
                    }

                    list.Add(candidate);
                }
            }

            return list;
        }

        /// <summary>从任意字符串里提取 TMDB id（支持 {tmdb-123}、[tmdbid=123]、tmdb-123、tmdbid 123）。</summary>
        public static int? ExtractTmdbId(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var m = PlexIdPattern.Match(text);
            if (!m.Success)
            {
                m = TmdbIdPattern.Match(text);
            }

            if (!m.Success)
            {
                return null;
            }

            int id;
            if (int.TryParse(m.Groups[1].Value, out id) && id > 0)
            {
                return id;
            }

            return null;
        }

        /// <summary>标题是否「能拿去搜」。纯数字、纯技术标签、只有符号的一律判为不可用。</summary>
        public static bool IsUsable(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            var t = EmojiPattern.Replace(title, " ").Trim();
            t = t.Trim('[', ']', '【', '】', '(', ')', '（', '）', '{', '}', '-', '_', '.', ' ');

            if (t.Length < 2)
            {
                return false;
            }

            if (PureNumber.IsMatch(t))
            {
                return false;
            }

            if (OnlyNoise.IsMatch(t) || SeasonNoise.IsMatch(t))
            {
                return false;
            }

            var cjk = t.Any(ch => ch >= 0x4e00 && ch <= 0x9fa5);
            var letters = t.Count(char.IsLetter);
            if (!cjk && letters < 2)
            {
                return false;
            }

            return true;
        }

        private static IEnumerable<TitleCandidate> Variants(string raw, string source)
        {
            var result = new List<TitleCandidate>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return result;
            }

            var cleanedRaw = CleanSegment(raw);

            // ① NameParser 的主结果（它已经会剥年份/季集/技术标签/发布组）
            Add(result, FromParsed(cleanedRaw, source));

            // ② 原名直接清洗（防止 NameParser 把中文名当噪音削掉）
            Add(result, new TitleCandidate { Title = CleanupTitle(cleanedRaw), Source = source });

            var baseTitle = (result.Count > 0 ? result[0].Title : CleanupTitle(cleanedRaw));

            // ③ 去掉 emoji / 尾部补充括号 / 尾部年份
            var noEmoji = CleanupTitle(EmojiPattern.Replace(baseTitle, " "));
            Add(result, new TitleCandidate { Title = noEmoji, Source = source + "·去符号" });

            var noTail = Regex.Replace(noEmoji, @"[\.\s\-_]*[\(（\[【][^\)）\]】]{0,40}[\)）\]】]\s*$", "").Trim();
            Add(result, new TitleCandidate { Title = noTail, Source = source + "·去尾部补充" });

            var noYear = Regex.Replace(noTail.Length > 0 ? noTail : noEmoji, @"[\.\s\-_]*[\(（]?\d{4}[\)）]?$", "").Trim();
            Add(result, new TitleCandidate { Title = noYear, Source = source + "·去年份" });

            // ④ 去掉开头的单字母/数字前缀（C沧元图 / D大主宰2 / 1.xxx）
            var stem = noYear.Length > 0 ? noYear : noEmoji;
            var noPrefix = Regex.Replace(stem, @"^[A-Za-z0-9][\.\s\-_]*(?=[^\x00-\x7F])", "").Trim();
            Add(result, new TitleCandidate { Title = noPrefix, Source = source + "·去前缀" });

            return result.Where(c => c != null && c.Title.Length > 0).ToList();
        }

        private static TitleCandidate FromParsed(string raw, string source)
        {
            ParsedName parsed;
            try
            {
                parsed = NameParser.Parse(raw);
            }
            catch (Exception)
            {
                return null;
            }

            if (parsed == null)
            {
                return null;
            }

            var title = CleanupTitle(parsed.Title);
            if (title.Length == 0)
            {
                return null;
            }

            return new TitleCandidate { Title = title, Year = parsed.Year, Source = source };
        }

        private static string CleanSegment(string raw)
        {
            var name = raw;
            if (name.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 5);
            }

            return name.Trim();
        }

        private static string CleanupTitle(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            var t = EmojiPattern.Replace(value, " ");
            t = Regex.Replace(t, @"\s+", " ").Trim();
            t = t.Trim('[', ']', '【', '】', '(', ')', '（', '）', '{', '}', '-', '_', '.', ' ');
            return t.Trim();
        }

        private static void Add(List<TitleCandidate> list, TitleCandidate candidate)
        {
            if (candidate == null || !IsUsable(candidate.Title))
            {
                return;
            }

            if (list.Any(c => string.Equals(c.Title, candidate.Title, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            list.Add(candidate);
        }
    }
}
