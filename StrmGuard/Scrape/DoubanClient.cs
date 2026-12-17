using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using StrmGuard.Core;

namespace StrmGuard.Scrape
{
    /// <summary>
    /// 豆瓣（无官方 API，用站点自己的两个公开端点）：
    ///   搜索：https://movie.douban.com/j/subject_suggest?q=片名   → JSON 数组
    ///   详情：https://movie.douban.com/subject/{id}/              → HTML，正则抽评分/评价人数/简介
    ///
    /// 注意事项（写死在这里，别指望它稳）：
    ///   - 必须带浏览器 UA + Referer，否则会返回 403；
    ///   - 详情页是 HTML，豆瓣改版就可能解析失败 → 失败只是"没有豆瓣数据"，不影响 TMDB 主流程；
    ///   - 它属于"额外请求"，所以要过闸门，且单独限速（DoubanPerMinute）。
    /// </summary>
    public sealed class DoubanClient
    {
        private const string SuggestUrl = "https://movie.douban.com/j/subject_suggest?q=";
        private const string SubjectUrl = "https://movie.douban.com/subject/";
        private const string BrowserUa =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36";

        private static readonly Regex RatingRegex = new Regex(
            @"property=""v:average""[^>]*>\s*([0-9.]+)\s*<", RegexOptions.Compiled);

        private static readonly Regex VotesRegex = new Regex(
            @"property=""v:votes""[^>]*>\s*([0-9]+)\s*<", RegexOptions.Compiled);

        private static readonly Regex IntroRegex = new Regex(
            @"<span[^>]*property=""v:summary""[^>]*>(.*?)</span>", RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex TitleRegex = new Regex(
            @"<span[^>]*property=""v:itemreviewed""[^>]*>(.*?)</span>", RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex YearRegex = new Regex(
            @"<span class=""year"">\((\d{4})\)</span>", RegexOptions.Compiled);

        private static readonly Regex PosterRegex = new Regex(
            @"<img[^>]*src=""([^""]+)""[^>]*rel=""v:image""", RegexOptions.Compiled);

        private static readonly Regex TagRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);

        private readonly IHttpClient _http;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly CloudDriveGovernor _governor;

        public DoubanClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;
        }

        /// <summary>按片名搜索，返回候选（含 id / 年份 / 海报）。</summary>
        public async Task<List<DoubanSuggestItem>> SearchAsync(string title, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return new List<DoubanSuggestItem>();
            }

            var url = SuggestUrl + Uri.EscapeDataString(title);
            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return new List<DoubanSuggestItem>();
            }

            try
            {
                var items = _json.DeserializeFromString<List<DoubanSuggestItem>>(body);
                return items ?? new List<DoubanSuggestItem>();
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 豆瓣搜索解析失败 - {0}", ex.Message);
                return new List<DoubanSuggestItem>();
            }
        }

        /// <summary>抓条目页，抽评分 / 评价人数 / 简介 / 海报。</summary>
        public async Task<DoubanSubject> GetSubjectAsync(string id, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            var url = SubjectUrl + id.Trim('/') + "/";
            var html = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                return null;
            }

            var subject = new DoubanSubject { Id = id };

            var rating = RatingRegex.Match(html);
            if (rating.Success)
            {
                double value;
                if (double.TryParse(rating.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value))
                {
                    subject.Rating = value;
                }
            }

            var votes = VotesRegex.Match(html);
            if (votes.Success)
            {
                int count;
                if (int.TryParse(votes.Groups[1].Value, out count))
                {
                    subject.Votes = count;
                }
            }

            var intro = IntroRegex.Match(html);
            if (intro.Success)
            {
                subject.Overview = Clean(intro.Groups[1].Value);
            }

            var title = TitleRegex.Match(html);
            if (title.Success)
            {
                subject.Title = Clean(title.Groups[1].Value);
            }

            var year = YearRegex.Match(html);
            if (year.Success)
            {
                int y;
                if (int.TryParse(year.Groups[1].Value, out y))
                {
                    subject.Year = y;
                }
            }

            var poster = PosterRegex.Match(html);
            if (poster.Success)
            {
                subject.PosterUrl = poster.Groups[1].Value;
            }

            return subject;
        }

        /// <summary>在候选里挑一条：优先同名 + 年份匹配 + type=movie。</summary>
        public static DoubanSuggestItem PickBest(List<DoubanSuggestItem> items, string title, int? year)
        {
            if (items == null || items.Count == 0)
            {
                return null;
            }

            var normalized = Normalize(title);

            return items
                .Where(i => i != null && !string.IsNullOrWhiteSpace(i.id))
                .OrderByDescending(i => string.Equals(Normalize(i.title), normalized, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(i => year.HasValue && i.YearValue == year.Value ? 1 : 0)
                .ThenByDescending(i => string.Equals(i.type, "movie", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .FirstOrDefault();
        }

        private async Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
        {
            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = 20000,
                AcceptHeader = "text/html,application/json;q=0.9,*/*;q=0.8",
                UserAgent = BrowserUa,
                Referer = "https://movie.douban.com/",
                EnableHttpCompression = true
            };

            using (var response = await _governor.SendAsync(_http, options, "GET", cancellationToken).ConfigureAwait(false))
            {
                if (response == null || response.Content == null)
                {
                    return null;
                }

                using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                {
                    return await reader.ReadToEndAsync().ConfigureAwait(false);
                }
            }
        }

        private static string Clean(string html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return null;
            }

            var text = TagRegex.Replace(html, " ");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return text.Length == 0 ? null : text;
        }

        private static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(value.Length);
            foreach (var c in value)
            {
                if (char.IsLetterOrDigit(c))
                {
                    builder.Append(char.ToLowerInvariant(c));
                }
            }

            return builder.ToString();
        }
    }

    public class DoubanSuggestItem
    {
        public string title { get; set; }
        public string id { get; set; }
        public string type { get; set; }
        public string year { get; set; }
        public string sub_title { get; set; }
        public string img { get; set; }
        public string url { get; set; }

        public int? YearValue
        {
            get
            {
                if (string.IsNullOrWhiteSpace(year))
                {
                    return null;
                }

                // 豆瓣的 year 字段有时是 "2009"，有时是 "2009-11-13"，取前四位数字即可
                var digits = new StringBuilder(4);
                foreach (var c in year.Trim())
                {
                    if (c >= '0' && c <= '9')
                    {
                        digits.Append(c);
                        if (digits.Length == 4)
                        {
                            break;
                        }
                    }
                    else if (digits.Length > 0)
                    {
                        break;
                    }
                }

                int y;
                return int.TryParse(digits.ToString(), out y) && y > 1800 ? (int?)y : null;
            }
        }
    }

    public class DoubanSubject
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public int? Year { get; set; }
        public double Rating { get; set; }
        public int Votes { get; set; }
        public string Overview { get; set; }
        public string PosterUrl { get; set; }
    }
}
