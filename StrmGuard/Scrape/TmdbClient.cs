using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using StrmGuard.Core;

namespace StrmGuard.Scrape
{
    /// <summary>TMDB v3 客户端。所有请求都经过风控闸门。</summary>
    public sealed class TmdbClient
    {
        /// <summary>TMDB API 根。默认官方，允许指向自建反代（结尾 /3 自动补齐）。</summary>
        private static string BaseUrl
        {
            get
            {
                var b = Plugin.Settings.TmdbApiBase;
                if (string.IsNullOrWhiteSpace(b))
                {
                    b = "https://api.themoviedb.org/3";
                }

                b = b.Trim().TrimEnd('/');
                return b.EndsWith("/3", StringComparison.Ordinal) ? b : b + "/3";
            }
        }

        /// <summary>TMDB 图片根。默认官方 CDN，允许指向自建镜像（结尾 /t/p 自动补齐）。</summary>
        private static string ImageBase
        {
            get
            {
                var b = Plugin.Settings.TmdbImageBase;
                if (string.IsNullOrWhiteSpace(b))
                {
                    b = "https://image.tmdb.org/t/p";
                }

                b = b.Trim().TrimEnd('/');
                return b.EndsWith("/t/p", StringComparison.Ordinal) ? b : b + "/t/p";
            }
        }

        private readonly IHttpClient _http;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly CloudDriveGovernor _governor;

        public TmdbClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;
        }

        public static string ImageUrl(string size, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }

            return ImageBase + "/" + (string.IsNullOrWhiteSpace(size) ? "original" : size) + "/" + path.TrimStart('/');
        }

        public async Task<List<TmdbSearchItem>> SearchMovieAsync(string query, int? year, string language, CancellationToken cancellationToken)
        {
            // {key} 是占位符，真正的 key 在 GetStringAsync 里按账号池轮询填进去
            var url = BaseUrl + "/search/movie?api_key={key}&query=" + Uri.EscapeDataString(query ?? "") +
                "&language=" + Uri.EscapeDataString(language ?? "zh-CN") + "&include_adult=false";

            if (year.HasValue)
            {
                url += "&year=" + year.Value;
            }

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            var response = SafeDeserialize<TmdbSearchResponse>(body);
            return response == null || response.results == null ? new List<TmdbSearchItem>() : response.results;
        }

        public async Task<List<TmdbSearchItem>> SearchTvAsync(string query, string language, CancellationToken cancellationToken)
        {
            var url = BaseUrl + "/search/tv?api_key={key}&query=" + Uri.EscapeDataString(query ?? "") +
                "&language=" + Uri.EscapeDataString(language ?? "zh-CN");

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            var response = SafeDeserialize<TmdbSearchResponse>(body);
            return response == null || response.results == null ? new List<TmdbSearchItem>() : response.results;
        }

        public async Task<TmdbMovie> GetMovieAsync(int id, string language, string fallbackLanguage, CancellationToken cancellationToken)
        {
            var primary = await GetMovieRawAsync(id, language, cancellationToken).ConfigureAwait(false);
            if (primary == null || string.IsNullOrWhiteSpace(primary.overview))
            {
                var fallback = await GetMovieRawAsync(id, fallbackLanguage, cancellationToken).ConfigureAwait(false);
                if (fallback != null)
                {
                    if (primary == null)
                    {
                        return fallback;
                    }

                    if (string.IsNullOrWhiteSpace(primary.overview))
                    {
                        primary.overview = fallback.overview;
                    }

                    if (string.IsNullOrWhiteSpace(primary.title))
                    {
                        primary.title = fallback.title;
                    }
                }
            }

            return primary;
        }

        private async Task<TmdbMovie> GetMovieRawAsync(int id, string language, CancellationToken cancellationToken)
        {
            var url = BaseUrl + "/movie/" + id + "?api_key={key}&language=" +
                Uri.EscapeDataString(language ?? "zh-CN") + "&append_to_response=credits";

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbMovie>(body);
        }

        /// <summary>
        /// 剧集（Series）详情。0.1.20 新增：Emby 自带的 TheMovieDb 元数据获取器在墙内直连不通，
        /// 剧集海报只能由插件自己取（走插件的出站代理 + TMDB Key）。
        /// </summary>
        public async Task<TmdbTv> GetTvAsync(int id, string language, CancellationToken cancellationToken)
        {
            var url = BaseUrl + "/tv/" + id + "?api_key={key}&language=" +
                Uri.EscapeDataString(language ?? "zh-CN") + "&append_to_response=credits,external_ids";

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbTv>(body);
        }

        public async Task<TmdbEpisode> GetEpisodeAsync(int tvId, int season, int episode, string language, CancellationToken cancellationToken)
        {
            var url = BaseUrl + "/tv/" + tvId + "/season/" + season + "/episode/" + episode +
                "?api_key={key}&language=" + Uri.EscapeDataString(language ?? "zh-CN") + "&append_to_response=credits";

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbEpisode>(body);
        }

        /// <summary>
        /// 剧集组列表（/tv/{id}/episode_groups）。
        /// 动漫的「分割季 / 跨季连续编号」在标准 /season/{s}/episode/{e} 上对不上，
        /// 必须靠剧集组按「绝对集号」重新映射。
        /// </summary>
        public async Task<List<TmdbEpisodeGroupRef>> GetEpisodeGroupsAsync(int tvId, CancellationToken cancellationToken)
        {
            var url = BaseUrl + "/tv/" + tvId + "/episode_groups?api_key={key}";
            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            var wrapper = SafeDeserialize<TmdbEpisodeGroupsResult>(body);
            return wrapper == null || wrapper.results == null
                ? new List<TmdbEpisodeGroupRef>()
                : wrapper.results;
        }

        /// <summary>剧集组详情：groups[].episodes[] 是完整集清单（含集名/简介/剧照）。</summary>
        public async Task<TmdbEpisodeGroup> GetEpisodeGroupAsync(string groupId, string language, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(groupId))
            {
                return null;
            }

            var url = BaseUrl + "/tv/episode_group/" + Uri.EscapeDataString(groupId.Trim()) +
                "?api_key={key}&language=" + Uri.EscapeDataString(language ?? "zh-CN");
            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbEpisodeGroup>(body);
        }

        private sealed class Fetched
        {
            public string Body;
            public int Status;
        }

        /// <summary>
        /// 所有 TMDB 请求的唯一出口。URL 里的 {key} 按账号池轮询填充；
        /// 遇到 401/403/429 就把这把 key 记成冷却、立刻换下一把重试（最多 3 把）。
        /// 账号池没开时只有主 key，行为与旧版一致。
        /// </summary>
        public async Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
        {
            var cfg = Plugin.Settings;
            var keyed = url != null && url.IndexOf("{key}", StringComparison.Ordinal) >= 0;

            var attempts = 1;
            if (keyed && cfg.TmdbKeyPoolEnabled)
            {
                attempts = Math.Min(3, Math.Max(1, ApiKeyPool.Effective(true, cfg.TmdbApiKey, cfg.TmdbApiKeys).Length));
            }

            Fetched last = null;

            for (var i = 0; i < attempts; i++)
            {
                string key = null;
                var requestUrl = url;

                if (keyed)
                {
                    key = ApiKeyPool.Next(ApiKeyPool.TmdbSource, cfg.TmdbKeyPoolEnabled, cfg.TmdbApiKey, cfg.TmdbApiKeys);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        return null;
                    }

                    requestUrl = url.Replace("{key}", Uri.EscapeDataString(key));
                }

                last = await SendOnceAsync(requestUrl, cancellationToken).ConfigureAwait(false);

                var rejected = last != null && (last.Status == 401 || last.Status == 403 || last.Status == 429);
                if (keyed && rejected)
                {
                    ApiKeyPool.Report(ApiKeyPool.TmdbSource, key, last.Status, "TMDB HTTP " + last.Status);
                    _logger.Warn("STRM Guard: TMDB key {0} 返回 {1}，换下一把", ApiKeyPool.Mask(key), last.Status);
                }

                // 没启用账号池，或不是 key 的问题（404/500/超时），直接返回，别拿别的 key 重试
                if (!keyed || !cfg.TmdbKeyPoolEnabled || !rejected)
                {
                    break;
                }
            }

            return last == null ? null : last.Body;
        }

        private async Task<Fetched> SendOnceAsync(string url, CancellationToken cancellationToken)
        {
            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = 20000,
                AcceptHeader = "application/json",
                UserAgent = "StrmGuard/0.1 (Emby plugin)",
                EnableHttpCompression = true
            };

            using (var response = await _governor.SendAsync(_http, options, "GET", cancellationToken).ConfigureAwait(false))
            {
                if (response == null)
                {
                    return new Fetched { Body = null, Status = 0 };
                }

                var status = (int)response.StatusCode;
                if (response.Content == null)
                {
                    return new Fetched { Body = null, Status = status };
                }

                using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                {
                    return new Fetched { Body = await reader.ReadToEndAsync().ConfigureAwait(false), Status = status };
                }
            }
        }

        private T SafeDeserialize<T>(string body) where T : class
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            try
            {
                return _json.DeserializeFromString<T>(body);
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: TMDB 响应解析失败 - {0}", ex.Message);
                return null;
            }
        }
    }

    public class TmdbSearchResponse
    {
        public int page { get; set; }
        public List<TmdbSearchItem> results { get; set; }
        public int total_results { get; set; }
    }

    public class TmdbSearchItem
    {
        public int id { get; set; }
        public string title { get; set; }
        public string name { get; set; }
        public string original_title { get; set; }
        public string original_name { get; set; }
        public string release_date { get; set; }
        public string first_air_date { get; set; }
        public string overview { get; set; }
        public double vote_average { get; set; }
        public int vote_count { get; set; }
        public string poster_path { get; set; }
        public string backdrop_path { get; set; }
        public double popularity { get; set; }

        public string DisplayTitle
        {
            get { return string.IsNullOrWhiteSpace(title) ? name : title; }
        }

        public string DisplayDate
        {
            get { return string.IsNullOrWhiteSpace(release_date) ? first_air_date : release_date; }
        }
    }

    public class TmdbGenre
    {
        public int id { get; set; }
        public string name { get; set; }
    }

    public class TmdbCompany
    {
        public int id { get; set; }
        public string name { get; set; }
    }

    public class TmdbCast
    {
        public int id { get; set; }
        public string name { get; set; }
        public string character { get; set; }
        public string profile_path { get; set; }
        public int order { get; set; }
    }

    public class TmdbCrew
    {
        public int id { get; set; }
        public string name { get; set; }
        public string job { get; set; }
        public string department { get; set; }
        public string profile_path { get; set; }
    }

    public class TmdbCredits
    {
        public List<TmdbCast> cast { get; set; }
        public List<TmdbCrew> crew { get; set; }
        public List<TmdbCast> guest_stars { get; set; }
    }

    public class TmdbMovie
    {
        public int id { get; set; }
        public string imdb_id { get; set; }
        public string title { get; set; }
        public string original_title { get; set; }
        public string overview { get; set; }
        public string tagline { get; set; }
        public string release_date { get; set; }
        public string status { get; set; }
        public string original_language { get; set; }
        public int? runtime { get; set; }
        public double vote_average { get; set; }
        public int vote_count { get; set; }
        public string poster_path { get; set; }
        public string backdrop_path { get; set; }
        public List<TmdbGenre> genres { get; set; }
        public List<TmdbCompany> production_companies { get; set; }
        public TmdbCredits credits { get; set; }

        public int? Year
        {
            get
            {
                if (string.IsNullOrWhiteSpace(release_date) || release_date.Length < 4)
                {
                    return null;
                }

                int year;
                return int.TryParse(release_date.Substring(0, 4), out year) ? (int?)year : null;
            }
        }
    }

    /// <summary>TMDB 的 /tv/{id} 返回体（只保留用得到的字段）。</summary>
    public class TmdbTv
    {
        public int id { get; set; }
        public string name { get; set; }
        public string original_name { get; set; }
        public string overview { get; set; }
        public string tagline { get; set; }
        public string first_air_date { get; set; }
        public string status { get; set; }
        public string original_language { get; set; }
        public int? number_of_seasons { get; set; }
        public int? number_of_episodes { get; set; }
        public double vote_average { get; set; }
        public int vote_count { get; set; }
        public string poster_path { get; set; }
        public string backdrop_path { get; set; }
        public List<TmdbGenre> genres { get; set; }
        public TmdbCredits credits { get; set; }
        public TmdbExternalIds external_ids { get; set; }

        public int? Year
        {
            get
            {
                if (string.IsNullOrWhiteSpace(first_air_date) || first_air_date.Length < 4)
                {
                    return null;
                }

                int year;
                return int.TryParse(first_air_date.Substring(0, 4), out year) ? (int?)year : null;
            }
        }
    }

    public class TmdbExternalIds
    {
        public string imdb_id { get; set; }
        public string tvdb_id { get; set; }
        public string tvrage_id { get; set; }
    }

    public class TmdbEpisode
    {
        public int id { get; set; }
        public string name { get; set; }
        public string overview { get; set; }
        public string air_date { get; set; }
        public int episode_number { get; set; }
        public int season_number { get; set; }
        public int? runtime { get; set; }
        public double vote_average { get; set; }
        public string still_path { get; set; }
        public TmdbCredits credits { get; set; }
    }

    /// <summary>/tv/{id}/episode_groups 的返回体。</summary>
    public class TmdbEpisodeGroupsResult
    {
        public int id { get; set; }
        public List<TmdbEpisodeGroupRef> results { get; set; }
    }

    /// <summary>剧集组摘要（type：1 首播顺序 / 2 绝对顺序 / 3 DVD / 4 数字 / 5 故事线 / 6 制作 / 7 电视）。</summary>
    public class TmdbEpisodeGroupRef
    {
        public string id { get; set; }
        public string name { get; set; }
        public int type { get; set; }
        public int group_count { get; set; }
        public int episode_count { get; set; }
    }

    /// <summary>/tv/episode_group/{id} 的返回体。</summary>
    public class TmdbEpisodeGroup
    {
        public string id { get; set; }
        public string name { get; set; }
        public int type { get; set; }
        public List<TmdbEpisodeGroupGroup> groups { get; set; }
    }

    public class TmdbEpisodeGroupGroup
    {
        public int order { get; set; }
        public List<TmdbEpisode> episodes { get; set; }
    }
}
