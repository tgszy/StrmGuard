using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
    /// 豆瓣（无官方 API）：
    ///   搜索（0.1.25 起首选）：https://m.douban.com/rexxar/api/v2/search/subjects?q=片名&amp;type=movie|tv  → JSON
    ///   详情（0.1.25 起首选）：https://m.douban.com/rexxar/api/v2/movie|tv/{id}                         → JSON
    ///   兜底（旧端点）：movie.douban.com/j/subject_suggest 与 movie.douban.com/subject/{id}/ 的 HTML
    ///
    /// 为什么换端点（2026-12 实测）：老的 /j/subject_suggest 对**未登录**请求一律返回 `[]`（HTTP 200 空数组），
    /// 于是每部片都被判成「豆瓣没有」，7 天占位越攒越多、缓存也永远命中不了。
    /// 移动端 rexxar 接口不需要 Cookie，只要移动 UA + Referer: https://m.douban.com/，20 条结果、带评分和海报。
    ///
    /// 注意事项（写死在这里，别指望它稳）：
    ///   - 必须带浏览器/移动端 UA + Referer，否则会 403；
    ///   - 豆瓣改版就可能解析失败 → 失败只是"没有豆瓣数据"，不影响 TMDB 主流程；
    ///   - 它属于"额外请求"，所以要过闸门，且单独限速（DoubanPerMinute）。
    /// </summary>
    public sealed class DoubanClient
    {
        private const string SuggestUrl = "https://movie.douban.com/j/subject_suggest?q=";
        private const string SubjectUrl = "https://movie.douban.com/subject/";
        private const string RexxarSearchUrl = "https://m.douban.com/rexxar/api/v2/search/subjects?q=";
        private const string RexxarDetailUrl = "https://m.douban.com/rexxar/api/v2/";

        private const string BrowserUa =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36";

        /// <summary>rexxar 接口只认移动端 UA（PC UA 会 403 / 返回空）。</summary>
        private const string MobileUa =
            "Mozilla/5.0 (iPhone; CPU iPhone OS 14_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/14.0 Mobile/15E148 Safari/604.1";

        private const string MobileReferer = "https://m.douban.com/";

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
        private readonly List<DoubanIdentity> _identities;
        private DoubanIdentity _identity;

        /// <summary>
        /// 本次调用到底是「豆瓣确实没有这条」还是「请求被限流/出错」。
        /// 0.1.25：不区分这个，就会把 403 当成"无匹配"落 7 天占位，越跑越空。
        /// 非空 = 出错，上层不要落占位。
        /// </summary>
        public string LastError { get; private set; }

        public DoubanClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;

            // 0.1.29：豆瓣身份池（多 UA + 可选 Cookie 轮询）。豆瓣没有 API Key，
            // 能「扩配额」的等效手段就是换身份、摊开风控；池没开时就是内置 3 个移动 UA 轮询。
            _identities = DoubanIdentityPool.Build(Plugin.Settings);
            _identity = DoubanIdentityPool.Next(_identities);
        }

        /// <summary>按片名搜索，返回候选（含 id / 年份 / 海报）。kind：movie（默认）或 tv。</summary>
        public async Task<List<DoubanSuggestItem>> SearchAsync(string title, CancellationToken cancellationToken, string kind = "movie")
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return new List<DoubanSuggestItem>();
            }

            LastError = null;

            // 首选：移动端 rexxar 接口（不需要登录 Cookie）
            var rexxar = await SearchRexxarAsync(title, kind, cancellationToken).ConfigureAwait(false);
            if (rexxar != null && rexxar.Count > 0)
            {
                return rexxar;
            }

            // 兜底：老 suggest 端点（现在多半返回空数组，留着以防豆瓣回滚）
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

        /// <summary>移动端 rexxar 搜索：不需要 Cookie，返回 20 条带评分/海报的结果。</summary>
        private async Task<List<DoubanSuggestItem>> SearchRexxarAsync(string title, string kind, CancellationToken cancellationToken)
        {
            var type = string.Equals(kind, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
            var url = RexxarSearchUrl + Uri.EscapeDataString(title) + "&type=" + type;

            var body = await GetStringAsync(url, cancellationToken, MobileUa, MobileReferer).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            try
            {
                var root = _json.DeserializeFromString<RexxarSearchRoot>(body);
                if (root == null || root.subjects == null || root.subjects.items == null)
                {
                    // 豆瓣的限流/风控返回体：{"msg":"invalid_request_1284"...}，不能当成"没有这条"
                    LastError = "豆瓣返回非预期结构：" + (body.Length > 120 ? body.Substring(0, 120) : body);
                    _logger.Info("STRM Guard: 豆瓣搜索返回结构不认识（rexxar），前 80 字：{0}",
                        body.Length > 80 ? body.Substring(0, 80) : body);
                    return null;
                }

                var list = new List<DoubanSuggestItem>();
                foreach (var item in root.subjects.items)
                {
                    var target = item == null ? null : item.target;
                    if (target == null || string.IsNullOrWhiteSpace(target.id))
                    {
                        continue;
                    }

                    list.Add(new DoubanSuggestItem
                    {
                        id = target.id,
                        title = target.title,
                        year = target.year,
                        img = target.cover_url,
                        type = type,
                        sub_title = target.card_subtitle
                    });
                }

                return list;
            }
            catch (Exception ex)
            {
                LastError = "豆瓣搜索解析失败：" + ex.Message;
                _logger.Info("STRM Guard: 豆瓣搜索解析失败（rexxar）- {0}", ex.Message);
                return null;
            }
        }

        /// <summary>抓条目详情，抽评分 / 评价人数 / 简介 / 海报（rexxar JSON 优先，HTML 兜底）。</summary>
        public async Task<DoubanSubject> GetSubjectAsync(string id, CancellationToken cancellationToken, string kind = "movie")
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            var cleanId = id.Trim('/');
            var rexxar = await GetSubjectRexxarAsync(cleanId, kind, cancellationToken).ConfigureAwait(false);
            if (rexxar != null)
            {
                return rexxar;
            }

            var url = SubjectUrl + cleanId + "/";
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

        /// <summary>移动端 rexxar 详情：JSON，比 HTML 正则稳（豆瓣改版才会坏）。</summary>
        private async Task<DoubanSubject> GetSubjectRexxarAsync(string id, string kind, CancellationToken cancellationToken)
        {
            var type = string.Equals(kind, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
            var url = RexxarDetailUrl + type + "/" + id;

            string body;
            try
            {
                body = await GetStringAsync(url, cancellationToken, MobileUa, MobileReferer).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 豆瓣详情请求失败（rexxar）{0} - {1}", id, ex.Message);
                return null;
            }

            if (string.IsNullOrWhiteSpace(body) || body.IndexOf("\"code\":404", StringComparison.Ordinal) >= 0)
            {
                return null;
            }

            try
            {
                var dto = _json.DeserializeFromString<RexxarDetail>(body);
                if (dto == null || string.IsNullOrWhiteSpace(dto.title))
                {
                    return null;
                }

                var subject = new DoubanSubject
                {
                    Id = id,
                    Title = dto.title.Trim(),
                    Overview = string.IsNullOrWhiteSpace(dto.intro) ? null : dto.intro.Trim(),
                    PosterUrl = dto.pic == null ? null : FirstNonEmpty(dto.pic.large, dto.pic.normal, dto.cover_url)
                };

                if (dto.rating != null)
                {
                    subject.Rating = dto.rating.value;
                    if (dto.rating.count > 0)
                    {
                        subject.Votes = dto.rating.count;
                    }
                }

                int year;
                if (!string.IsNullOrWhiteSpace(dto.year) &&
                    int.TryParse(dto.year.Length > 4 ? dto.year.Substring(0, 4) : dto.year, out year))
                {
                    subject.Year = year;
                }

                return subject;
            }
            catch (Exception ex)
            {
                _logger.Info("STRM Guard: 豆瓣详情解析失败（rexxar）{0} - {1}", id, ex.Message);
                return null;
            }
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return v;
                }
            }

            return null;
        }

        private async Task<string> GetStringAsync(string url, CancellationToken cancellationToken, string ua = null, string referer = null)
        {
            var attempt = 0;

            while (true)
            {
                attempt++;

                var identity = _identity;
                var agent = identity != null && !string.IsNullOrWhiteSpace(identity.UserAgent)
                    ? identity.UserAgent
                    : (ua ?? BrowserUa);

                // 0.1.25：豆瓣改用原生 HttpClient。
                // 走 Emby 的 IHttpClient 时，rexxar 接口稳定返回 invalid_request_1284（同 IP、同 UA 用 curl/python 都正常），
                // 说明是传输层差异（Emby 的 HttpWebRequest 路径会带自己的连接/编码行为），绕开它最省事。
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", agent);
                    request.Headers.TryAddWithoutValidation("Referer", referer ?? "https://movie.douban.com/");
                    request.Headers.TryAddWithoutValidation("Accept", "text/html,application/json;q=0.9,*/*;q=0.8");
                    request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");

                    if (identity != null && !string.IsNullOrWhiteSpace(identity.Cookie))
                    {
                        request.Headers.TryAddWithoutValidation("Cookie", identity.Cookie);
                    }

                    using (var response = await Shared().SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }

                        var code = (int)response.StatusCode;

                        // 403 / 429 = 这个身份被豆瓣限流：换下一个身份再试一次，别整轮放弃
                        if ((code == 403 || code == 429) && attempt < 2 && _identities != null && _identities.Count > 1)
                        {
                            _identity = DoubanIdentityPool.Next(_identities);
                            _logger.Debug("STRM Guard: 豆瓣 HTTP {0}，切换访问身份重试（{1}）", code,
                                _identity == null ? "" : _identity.Label);
                            continue;
                        }

                        throw new InvalidOperationException("豆瓣 HTTP " + code + "（403 = 限流，稍后重试）");
                    }
                }
            }
        }

        private static readonly object ClientSync = new object();
        private static HttpClient _client;

        /// <summary>直连的 HttpClient（豆瓣是站内站点，不需要借道墙外代理）。</summary>
        private static HttpClient Shared()
        {
            if (_client == null)
            {
                lock (ClientSync)
                {
                    if (_client == null)
                    {
                        var handler = new HttpClientHandler
                        {
                            UseProxy = false,
                            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
                        };

                        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
                    }
                }
            }

            return _client;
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

    // ── 移动端 rexxar 接口的返回结构（0.1.25）──

    public class RexxarSearchRoot
    {
        public RexxarSearchSubjects subjects { get; set; }
    }

    public class RexxarSearchSubjects
    {
        public List<RexxarSearchItem> items { get; set; }
    }

    public class RexxarSearchItem
    {
        public RexxarSearchTarget target { get; set; }
    }

    public class RexxarSearchTarget
    {
        public string id { get; set; }
        public string title { get; set; }
        public string year { get; set; }
        public string cover_url { get; set; }
        public string card_subtitle { get; set; }
    }

    public class RexxarDetail
    {
        public string id { get; set; }
        public string title { get; set; }
        public string year { get; set; }
        public string intro { get; set; }
        public string cover_url { get; set; }
        public RexxarRating rating { get; set; }
        public RexxarPic pic { get; set; }
    }

    public class RexxarRating
    {
        public double value { get; set; }
        public int count { get; set; }
    }

    public class RexxarPic
    {
        public string large { get; set; }
        public string normal { get; set; }
    }
}
