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

        public async Task<OmdbMovie> GetAsync(string imdbId, string title, int? year, CancellationToken cancellationToken)
        {
            var key = Plugin.Settings.OmdbApiKey;
            if (string.IsNullOrWhiteSpace(key))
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

            var url = BaseUrl + "?apikey=" + Uri.EscapeDataString(key) + "&" + query + "&plot=short&r=json";

            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = 15000,
                AcceptHeader = "application/json",
                UserAgent = "StrmGuard/0.3 (Emby plugin)",
                EnableHttpCompression = true
            };

            try
            {
                using (var response = await _governor.SendAsync(_http, options, "GET", cancellationToken).ConfigureAwait(false))
                {
                    if (response == null || response.Content == null)
                    {
                        return null;
                    }

                    string body;
                    using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                    {
                        body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    }

                    if (string.IsNullOrWhiteSpace(body))
                    {
                        return null;
                    }

                    var movie = _json.DeserializeFromString<OmdbMovie>(body);
                    if (movie == null || string.Equals(movie.Response, "False", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.Debug("STRM Guard: OMDb 未命中 {0}", title);
                        return null;
                    }

                    return movie;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: OMDb 请求失败 - {0}", ex.Message);
                return null;
            }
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
