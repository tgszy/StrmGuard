using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace StrmGuard.Scrape
{
    public sealed class ParsedName
    {
        public string Title { get; set; }
        public int? Year { get; set; }
        public bool IsEpisode { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }

        public override string ToString()
        {
            return string.Format("{0} ({1}){2}", Title, Year,
                IsEpisode ? string.Format(" S{0:D2}E{1:D2}", Season, Episode) : "");
        }
    }

    /// <summary>
    /// 从 strm 文件名里解析片名/年份/季集。
    /// 目标不是 100% 智能，而是把常见发布组命名里的噪音去掉：
    ///   阿凡达：水之道.2022.2160p.WEB-DL.H265.10bit-OurTV.strm  ->  阿凡达：水之道 / 2022
    ///   [GM-Team][名侦探柯南][1200][1080P][HEVC].strm            ->  名侦探柯南
    /// </summary>
    public static class NameParser
    {
        private static readonly string[] NoiseTokens =
        {
            "2160p", "1080p", "1080i", "720p", "576p", "480p", "4k", "8k", "uhd",
            "bluray", "blu-ray", "bdrip", "brrip", "web-dl", "webdl", "webrip", "web", "hdtv", "dvdrip",
            "remux", "hdr", "hdr10", "dolby vision", "dv", "sdr", "10bit", "8bit", "hi10p",
            "x264", "x265", "h264", "h265", "hevc", "avc", "av1", "vp9",
            "aac", "ac3", "eac3", "dts", "dts-hd", "truehd", "atmos", "flac", "ddp", "dd5.1", "ddp5.1",
            "chs", "cht", "chinese", "mandarin", "cantonese", "eng", "jpn", "japanese",
            "中字", "简繁", "简体", "繁体", "国语", "粤语", "双语", "中英", "内封", "内嵌", "无字",
            "proper", "repack", "extended", "remastered", "imax", "complete", "uncut", "multi", "dual", "audio",
            "h265-hevc", "ma", "5.1", "7.1", "2.0"
        };

        private static readonly Regex SxxExx = new Regex(
            @"(?<![A-Za-z0-9])[Ss](\d{1,2})[\s._-]*[Ee](\d{1,4})",
            RegexOptions.Compiled);

        private static readonly Regex CnEpisode = new Regex(
            @"第\s*(\d{1,4})\s*[集话話]",
            RegexOptions.Compiled);

        private static readonly Regex SeasonOnly = new Regex(
            @"(?<![A-Za-z0-9])[Ss]eason[\s._-]*(\d{1,2})|第\s*(\d{1,2})\s*季",
            RegexOptions.Compiled);

        private static readonly Regex YearToken = new Regex(
            @"(?<![0-9])(19[2-9]\d|20[0-4]\d)(?![0-9])",
            RegexOptions.Compiled);

        private static readonly Regex BracketGroup = new Regex(
            @"[\[【]([^\]】]*)[\]】]",
            RegexOptions.Compiled);

        private static readonly Regex ParenGroup = new Regex(
            @"[\(（]([^\)）]*)[\)）]",
            RegexOptions.Compiled);

        private static readonly Regex Cjk = new Regex(@"[\u4e00-\u9fa5]", RegexOptions.Compiled);

        public static ParsedName Parse(string pathOrName)
        {
            var parsed = new ParsedName { Title = "" };
            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                return parsed;
            }

            var name = pathOrName;
            try
            {
                name = Path.GetFileName(name);
            }
            catch (Exception)
            {
            }

            if (name.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 5);
            }

            var working = name.Replace('_', ' ').Replace('.', ' ');

            // ── 年份：先在最原始的串里取最后一个年份，再把年份 token 全部抹掉
            var years = YearToken.Matches(working);
            if (years.Count > 0)
            {
                parsed.Year = int.Parse(years[years.Count - 1].Value);
                working = YearToken.Replace(working, " ");
            }

            // ── 季集：截断到季集之前
            var sxxexx = SxxExx.Match(working);
            if (sxxexx.Success)
            {
                parsed.IsEpisode = true;
                parsed.Season = int.Parse(sxxexx.Groups[1].Value);
                parsed.Episode = int.Parse(sxxexx.Groups[2].Value);
                working = working.Substring(0, sxxexx.Index);
            }
            else
            {
                var season = SeasonOnly.Match(working);
                if (season.Success)
                {
                    parsed.IsEpisode = true;
                    parsed.Season = ToInt(season.Groups[1].Success ? season.Groups[1].Value : season.Groups[2].Value);
                    working = working.Substring(0, season.Index);
                }
                else
                {
                    var cn = CnEpisode.Match(working);
                    if (cn.Success)
                    {
                        parsed.IsEpisode = true;
                        parsed.Episode = ToInt(cn.Groups[1].Value);
                        working = working.Substring(0, cn.Index);
                    }
                    else
                    {
                        // 0.1.30：发布组命名集号还有两种常见写法，以前全丢了
                        //   [GM-Team][名侦探柯南][1200][1080P][HEVC]  → 1200 是集号（纯数字方括号，取最大的）
                        //   某某剧 - 12                                  → 尾部短横线后是集号
                        var bracketEpisode = PickBracketNumber(working);
                        if (bracketEpisode.HasValue)
                        {
                            parsed.IsEpisode = true;
                            parsed.Season = 1;
                            parsed.Episode = bracketEpisode.Value;
                        }
                        else
                        {
                            var tailNumber = Regex.Match(working, @"(?<![A-Za-z0-9])[-–—]\s*(\d{1,4})\s*$");
                            if (tailNumber.Success)
                            {
                                parsed.IsEpisode = true;
                                parsed.Season = 1;
                                parsed.Episode = ToInt(tailNumber.Groups[1].Value);
                                working = working.Substring(0, tailNumber.Index);
                            }
                        }
                    }
                }
            }

            // ── 方括号分组：技术标签丢掉，但先记住内容，避免 [字幕组][剧名] 这种写法把剧名也丢掉
            var bracketContents = new List<string>();
            working = BracketGroup.Replace(working, m =>
            {
                bracketContents.Add(m.Groups[1].Value.Trim());
                return " ";
            });

            // ── 圆括号内容基本都是附加信息
            working = ParenGroup.Replace(working, " ");

            // ── 噪音词
            foreach (var token in NoiseTokens)
            {
                working = Regex.Replace(working,
                    @"(?<![A-Za-z0-9])" + Regex.Escape(token) + @"(?![A-Za-z0-9])",
                    " ", RegexOptions.IgnoreCase);
            }

            // ── 发布组：最后一个 '-' 之后、且不含中文的部分
            var dashIndex = working.LastIndexOf('-');
            if (dashIndex > 0 && dashIndex < working.Length - 1)
            {
                var tail = working.Substring(dashIndex + 1).Trim();
                if (tail.Length > 0 && !Cjk.IsMatch(tail))
                {
                    working = working.Substring(0, dashIndex);
                }
            }

            working = Cleanup(working);

            if (working.Length == 0)
            {
                // 0.1.30：《1917》《2012》《2046》《1994》这类片名就是年份。
                // 年份 token 被抹干净后没剩东西，就把第一个年份 token 还给片名（Year 仍取最后一个）。
                if (years.Count > 0)
                {
                    parsed.Title = years[0].Value;
                    return parsed;
                }

                working = PickBracketName(bracketContents) ?? Cleanup(name);
            }

            parsed.Title = working;
            return parsed;
        }

        private static string Cleanup(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }

            var result = Regex.Replace(value, @"\s+", " ");
            result = result.Replace("[", " ").Replace("]", " ").Replace("【", " ").Replace("】", " ");
            result = Regex.Replace(result, @"\s+", " ").Trim();
            result = Regex.Replace(result, @"^[\s\-–—_]+|[\s\-–—_]+$", "");
            return result.Trim();
        }

        /// <summary>
        /// 方括号里的纯数字集号：[GM-Team][名侦探柯南][1200][1080P] 里取 1200。
        /// 多个纯数字方括号时取最大的（集号通常比季号/版本号大）。
        /// </summary>
        private static int? PickBracketNumber(string working)
        {
            if (string.IsNullOrEmpty(working))
            {
                return null;
            }

            var best = 0;
            foreach (Match match in Regex.Matches(working, @"[\[【]\s*(\d{1,4})\s*[\]】]"))
            {
                int number;
                if (!int.TryParse(match.Groups[1].Value, out number))
                {
                    continue;
                }

                if (number < 1 || number > 9999)
                {
                    continue;
                }

                if (number > best)
                {
                    best = number;
                }
            }

            return best > 0 ? (int?)best : null;
        }

        private static string PickBracketName(List<string> contents)
        {
            if (contents == null || contents.Count == 0)
            {
                return null;
            }

            // 优先中文（字幕组标签通常没有中文）
            var chinese = contents.FirstOrDefault(c => Cjk.IsMatch(c) && c.Length >= 2);
            if (chinese != null)
            {
                return chinese;
            }

            // 其次取最长的、不像纯技术标签的内容
            return contents
                .Where(c => c.Length >= 3)
                .Where(c => !Regex.IsMatch(c, @"^\d+$"))
                .Where(c => !Regex.IsMatch(c, @"^(?i:hevc|avc|x26[45]|h26[45]|1080p|2160p|720p|4k|web[- ]?dl|bluray|remux)$"))
                .OrderByDescending(c => c.Length)
                .FirstOrDefault();
        }

        private static int? ToInt(string value)
        {
            int number;
            return int.TryParse(value, out number) ? (int?)number : null;
        }
    }
}
