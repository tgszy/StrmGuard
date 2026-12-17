using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// Fanart.tv：补 TMDB 没有的两类图——透明 logo（clearlogo）和高清背景（moviebackground）。
    /// 免费 key 需要申请，个人使用无次数压力；按 tmdb id 查，命中率取决于社区上传量。
    /// </summary>
    public sealed class FanartClient
    {
        private const string BaseUrl = "https://webservice.fanart.tv/v3/movies/";

        private readonly IHttpClient _http;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly CloudDriveGovernor _governor;

        public FanartClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;
        }

        public async Task<FanartResult> GetAsync(int tmdbId, CancellationToken cancellationToken)
        {
            var key = Plugin.Settings.FanartApiKey;
            if (string.IsNullOrWhiteSpace(key) || tmdbId <= 0)
            {
                return null;
            }

            var url = BaseUrl + tmdbId + "?api_key=" + Uri.EscapeDataString(key);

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

                    var payload = _json.DeserializeFromString<FanartPayload>(body);
                    if (payload == null)
                    {
                        return null;
                    }

                    return new FanartResult
                    {
                        LogoUrl = First(payload.hdmovielogo) ?? First(payload.movielogo),
                        ClearArtUrl = First(payload.hdmovieclearart) ?? First(payload.movieart),
                        BackgroundUrl = First(payload.moviebackground) ?? First(payload.movethumb),
                        PosterUrl = First(payload.movieposter)
                    };
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: Fanart.tv 请求失败 - {0}", ex.Message);
                return null;
            }
        }

        private static string First(List<FanartImage> images)
        {
            if (images == null || images.Count == 0)
            {
                return null;
            }

            return images
                .Where(i => i != null && !string.IsNullOrWhiteSpace(i.url))
                .OrderByDescending(i => i.likes)
                .Select(i => i.url)
                .FirstOrDefault();
        }
    }

    public class FanartPayload
    {
        public string name { get; set; }
        public List<FanartImage> movieposter { get; set; }
        public List<FanartImage> moviebackground { get; set; }
        public List<FanartImage> movieart { get; set; }
        public List<FanartImage> hdmovieclearart { get; set; }
        public List<FanartImage> movielogo { get; set; }
        public List<FanartImage> hdmovielogo { get; set; }
        public List<FanartImage> movethumb { get; set; }
    }

    public class FanartImage
    {
        public string id { get; set; }
        public string url { get; set; }
        public string lang { get; set; }
        public string likes { get; set; }
    }

    public class FanartResult
    {
        public string LogoUrl { get; set; }
        public string ClearArtUrl { get; set; }
        public string BackgroundUrl { get; set; }
        public string PosterUrl { get; set; }
    }
}
