using System;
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
    /// <summary>
    /// OMDb：拿 IMDb 评分 / 分级 / 时长 / 导演 / 演员（英文）。
    /// 免费 key 每天 1000 次，够用；用 imdb id 查最准，没有就用片名 + 年份。
    /// </summary>
    public sealed class OmdbClient
    {
        private const string BaseUrl = "https://www.omdbapi.com/";

        private readonly IHttpClient _http;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly CloudDriveGovernor _governor;

        public OmdbClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;
        }

        /// <summary>
        /// 按 imdb id 或片名+年份查。开了账号池就轮询 OmdbApiKey + OmdbApiKeys。
        /// 注意 OMDb 的坑：key 无效时 HTTP 仍是 200，body 里是 {"Response":"False","Error":"Invalid API key!"}，
        /// 所以这种也要当 401 处理并换下一把。
        /// </summary>
        public async Task<OmdbMovie> GetAsync(string imdbId, string title, int? year, CancellationToken cancellationToken)
        {
            var cfg = Plugin.Settings;
            var keys = ApiKeyPool.Effective(cfg.OmdbKeyPoolEnabled, cfg.OmdbApiKey, cfg.OmdbApiKeys);
            if (keys.Length == 0)
            {
                return null;
            }

            string query;
            if (!string.IsNullOrWhiteSpace(imdbId))
            {
                query = "i=" + Uri.EscapeDataString(imdbId);
            }
            else if (!string.IsNullOrWhiteSpace(title))
            {
                query = "t=" + Uri.EscapeDataString(title);
                if (year.HasValue)
                {
                    query += "&y=" + year.Value;
                }
            }
            else
            {
                return null;
            }

            var attempts = cfg.OmdbKeyPoolEnabled ? Math.Min(3, keys.Length) : 1;

            for (var i = 0; i < attempts; i++)
            {
                var key = ApiKeyPool.Next(ApiKeyPool.OmdbSource, cfg.OmdbKeyPoolEnabled, cfg.OmdbApiKey, cfg.OmdbApiKeys);
                if (string.IsNullOrWhiteSpace(key))
                {
                    return null;
                }

                var url = BaseUrl + "?apikey=" + Uri.EscapeDataString(key) + "&" + query + "&plot=short&r=json";

                string body;
                var status = 0;

                try
                {
                    var options = new HttpRequestOptions
                    {
                        Url = url,
                        TimeoutMs = 15000,
                        AcceptHeader = "application/json",
                        UserAgent = "StrmGuard/0.3 (Emby plugin)",
                        EnableHttpCompression = true
                    };

                    using (var response = await _governor.SendAsync(_http, options, "GET", cancellationToken).ConfigureAwait(false))
                    {
                        if (response == null || response.Content == null)
                        {
                            return null;
                        }

                        status = (int)response.StatusCode;
                        using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                        {
                            body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (RiskControlException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Debug("STRM Guard: OMDb 请求失败 - {0}", ex.Message);
                    return null;
                }

                if (status == 401 || status == 403 || status == 429)
                {
                    ApiKeyPool.Report(ApiKeyPool.OmdbSource, key, status, "OMDb HTTP " + status);
                    _logger.Warn("STRM Guard: OMDb key {0} 返回 {1}，换下一把", ApiKeyPool.Mask(key), status);
                    continue;
                }

                if (status != 200 || string.IsNullOrWhiteSpace(body))
                {
                    return null;
                }

                var movie = _json.DeserializeFromString<OmdbMovie>(body);
                if (movie != null && string.Equals(movie.Response, "False", StringComparison.OrdinalIgnoreCase))
                {
                    // OMDb 把「key 无效 / 配额用尽」都塞在 200 的 body 里
                    var invalidKey = body.IndexOf("Invalid API key", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     body.IndexOf("Request limit reached", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (invalidKey)
                    {
                        ApiKeyPool.Report(ApiKeyPool.OmdbSource, key, 401, "OMDb 返回 key 无效/超限");
                        _logger.Warn("STRM Guard: OMDb key {0} 无效或超限，换下一把", ApiKeyPool.Mask(key));
                        continue;
                    }

                    _logger.Debug("STRM Guard: OMDb 未命中 {0}", title);
                    return null;
                }

                return movie;
            }

            return null;
        }
    }

    public class OmdbMovie
    {
        public string Title { get; set; }
        public string Year { get; set; }
        public string Rated { get; set; }
        public string Released { get; set; }
        public string Runtime { get; set; }
        public string Genre { get; set; }
        public string Director { get; set; }
        public string Actors { get; set; }
        public string Plot { get; set; }
        public string Language { get; set; }
        public string Country { get; set; }
        public string Awards { get; set; }
        public string Poster { get; set; }
        public string Metascore { get; set; }
        public string imdbRating { get; set; }
        public string imdbVotes { get; set; }
        public string imdbID { get; set; }
        public string Response { get; set; }

        /// <summary>"142 min" → 142。</summary>
        public int? RuntimeMinutes
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Runtime))
                {
                    return null;
                }

                var digits = new string(System.Linq.Enumerable.ToArray(
                    System.Linq.Enumerable.Where(Runtime, char.IsDigit)));
                int minutes;
                return int.TryParse(digits, out minutes) ? (int?)minutes : null;
            }
        }

        public double? ImdbRating
        {
            get
            {
                double value;
                return double.TryParse(imdbRating, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value) ? (double?)value : null;
            }
        }

        public int? ImdbVotes
        {
            get
            {
                if (string.IsNullOrWhiteSpace(imdbVotes))
                {
                    return null;
                }

                var digits = new string(System.Linq.Enumerable.ToArray(
                    System.Linq.Enumerable.Where(imdbVotes, char.IsDigit)));
                int value;
                return int.TryParse(digits, out value) ? (int?)value : null;
            }
        }

        public int? YearValue
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Year) || Year.Length < 4)
                {
                    return null;
                }

                int value;
                return int.TryParse(Year.Substring(0, 4), out value) ? (int?)value : null;
            }
        }
    }
}
