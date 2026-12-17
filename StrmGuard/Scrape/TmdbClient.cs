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
            var url = string.Format("{0}/search/movie?api_key={1}&query={2}&language={3}&include_adult=false",
                BaseUrl, Uri.EscapeDataString(Plugin.Settings.TmdbApiKey), Uri.EscapeDataString(query ?? ""), Uri.EscapeDataString(language ?? "zh-CN"));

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
            var url = string.Format("{0}/search/tv?api_key={1}&query={2}&language={3}",
                BaseUrl, Uri.EscapeDataString(Plugin.Settings.TmdbApiKey), Uri.EscapeDataString(query ?? ""), Uri.EscapeDataString(language ?? "zh-CN"));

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
            var url = string.Format("{0}/movie/{1}?api_key={2}&language={3}&append_to_response=credits",
                BaseUrl, id, Uri.EscapeDataString(Plugin.Settings.TmdbApiKey), Uri.EscapeDataString(language ?? "zh-CN"));

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbMovie>(body);
        }

        public async Task<TmdbEpisode> GetEpisodeAsync(int tvId, int season, int episode, string language, CancellationToken cancellationToken)
        {
            var url = string.Format("{0}/tv/{1}/season/{2}/episode/{3}?api_key={4}&language={5}&append_to_response=credits",
                BaseUrl, tvId, season, episode,
                Uri.EscapeDataString(Plugin.Settings.TmdbApiKey), Uri.EscapeDataString(language ?? "zh-CN"));

            var body = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return SafeDeserialize<TmdbEpisode>(body);
        }

        public async Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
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
}
