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

namespace StrmGuard.Subtitles
{
    /// <summary>
    /// OpenSubtitles REST v1 客户端（api.opensubtitles.com）。
    /// 只需要 Api-Key 就能匿名搜索/下载（有限额）；配置了账号则先登录拿 token，额度更高。
    /// </summary>
    public sealed class OpenSubtitlesClient
    {
        private const string BaseUrl = "https://api.opensubtitles.com/api/v1";
        private const string UserAgent = "StrmGuard v0.1";

        private readonly IHttpClient _http;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly CloudDriveGovernor _governor;

        private string _token;
        private DateTime _tokenExpiresUtc = DateTime.MinValue;

        public OpenSubtitlesClient(IHttpClient http, IJsonSerializer json, ILogger logger)
        {
            _http = http;
            _json = json;
            _logger = logger;
            _governor = StrmGuardRuntime.Current.Governor;
        }

        private static bool HasApiKey
        {
            get
            {
                var cfg = Plugin.Settings;
                return ApiKeyPool.Effective(cfg.OpenSubtitlesKeyPoolEnabled, cfg.OpenSubtitlesApiKey, cfg.OpenSubtitlesApiKeys).Length > 0;
            }
        }

        /// <summary>按语言顺序找第一条字幕，返回下载直链与文件名。</summary>
        public async Task<SubtitleDownload> FindAndDownloadAsync(
            int tmdbId,
            bool isEpisode,
            int? season,
            int? episode,
            string languages,
            CancellationToken cancellationToken)
        {
            if (!HasApiKey || tmdbId <= 0)
            {
                return null;
            }

            var languageList = string.IsNullOrWhiteSpace(languages) ? "zh-cn" : languages;

            foreach (var language in languageList.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var lang = language.Trim();
                if (lang.Length == 0)
                {
                    continue;
                }

                var url = string.Format(
                    "{0}/subtitles?tmdb_id={1}&languages={2}&type={3}&order_by=download_count&order_direction=desc",
                    BaseUrl, tmdbId, Uri.EscapeDataString(lang), isEpisode ? "episode" : "movie");

                if (isEpisode && season.HasValue && episode.HasValue)
                {
                    url += "&season_number=" + season.Value + "&episode_number=" + episode.Value;
                }

                OsSearchResponse response;
                try
                {
                    var body = await RequestAsync(url, "GET", null, cancellationToken).ConfigureAwait(false);
                    response = string.IsNullOrWhiteSpace(body) ? null : SafeDeserialize<OsSearchResponse>(body);
                }
                catch (RiskControlException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warn("STRM Guard: 字幕搜索失败 - {0}", ex.Message);
                    continue;
                }

                if (response == null || response.data == null || response.data.Count == 0)
                {
                    continue;
                }

                var best = response.data
                    .Where(d => d.attributes != null && d.attributes.files != null && d.attributes.files.Count > 0)
                    .OrderByDescending(d => d.attributes.download_count)
                    .FirstOrDefault();

                if (best == null)
                {
                    continue;
                }

                var fileId = best.attributes.files[0].file_id;
                var download = await DownloadAsync(fileId, cancellationToken).ConfigureAwait(false);
                if (download == null)
                {
                    continue;
                }

                download.Language = lang;
                download.ReleaseName = best.attributes.release;
                return download;
            }

            return null;
        }

        private async Task<SubtitleDownload> DownloadAsync(int fileId, CancellationToken cancellationToken)
        {
            var payload = _json.SerializeToString(new OsDownloadRequest { file_id = fileId });
            var body = await RequestAsync(BaseUrl + "/download", "POST", payload, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            var response = SafeDeserialize<OsDownloadResponse>(body);
            if (response == null || string.IsNullOrWhiteSpace(response.link))
            {
                return null;
            }

            var bytes = await GetBytesAsync(response.link, cancellationToken).ConfigureAwait(false);
            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }

            return new SubtitleDownload
            {
                Content = bytes,
                FileName = response.file_name
            };
        }

        private async Task EnsureTokenAsync(CancellationToken cancellationToken)
        {
            var cfg = Plugin.Settings;
            if (string.IsNullOrWhiteSpace(cfg.OpenSubtitlesUsername) || string.IsNullOrWhiteSpace(cfg.OpenSubtitlesPassword))
            {
                return;
            }

            if (_token != null && DateTime.UtcNow < _tokenExpiresUtc)
            {
                return;
            }

            var payload = _json.SerializeToString(new OsLoginRequest
            {
                username = cfg.OpenSubtitlesUsername,
                password = cfg.OpenSubtitlesPassword
            });

            var body = await RequestAsync(BaseUrl + "/login", "POST", payload, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return;
            }

            var response = SafeDeserialize<OsLoginResponse>(body);
            if (response != null && !string.IsNullOrWhiteSpace(response.token))
            {
                _token = response.token;
                _tokenExpiresUtc = DateTime.UtcNow.AddHours(20);
                _logger.Info("STRM Guard: OpenSubtitles 登录成功");
            }
        }

        /// <summary>
        /// 所有 OpenSubtitles 请求的唯一出口。Api-Key 按账号池轮询（未启用时只有主 key）。
        /// 401/403/429 换下一把重试，最多 3 把。登录 token 属于账号、与 key 无关，这里不动。
        /// </summary>
        private async Task<string> RequestAsync(string url, string method, string jsonBody, CancellationToken cancellationToken)
        {
            await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);

            var cfg = Plugin.Settings;
            var keys = ApiKeyPool.Effective(cfg.OpenSubtitlesKeyPoolEnabled, cfg.OpenSubtitlesApiKey, cfg.OpenSubtitlesApiKeys);
            if (keys.Length == 0)
            {
                return null;
            }

            var attempts = cfg.OpenSubtitlesKeyPoolEnabled ? Math.Min(3, keys.Length) : 1;
            string lastBody = null;

            for (var i = 0; i < attempts; i++)
            {
                var key = ApiKeyPool.Next(ApiKeyPool.OpenSubtitlesSource, cfg.OpenSubtitlesKeyPoolEnabled,
                    cfg.OpenSubtitlesApiKey, cfg.OpenSubtitlesApiKeys);
                if (string.IsNullOrWhiteSpace(key))
                {
                    return lastBody;
                }

                var options = new HttpRequestOptions
                {
                    Url = url,
                    TimeoutMs = 20000,
                    UserAgent = UserAgent,
                    AcceptHeader = "application/json",
                    EnableHttpCompression = true
                };

                options.RequestHeaders["Api-Key"] = key;
                options.RequestHeaders["Accept"] = "application/json";

                if (!string.IsNullOrWhiteSpace(_token))
                {
                    options.RequestHeaders["Authorization"] = "Bearer " + _token;
                }

                if (!string.IsNullOrWhiteSpace(jsonBody))
                {
                    options.RequestContent = jsonBody.AsMemory();
                    options.RequestContentType = "application/json";
                    options.RequestHeaders["Content-Type"] = "application/json";
                }

                var status = 0;

                using (var response = await _governor.SendAsync(_http, options, method, cancellationToken).ConfigureAwait(false))
                {
                    if (response == null)
                    {
                        return lastBody;
                    }

                    status = (int)response.StatusCode;

                    if (response.Content != null)
                    {
                        using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                        {
                            lastBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        lastBody = null;
                    }
                }

                if (status == 401 || status == 403 || status == 429)
                {
                    ApiKeyPool.Report(ApiKeyPool.OpenSubtitlesSource, key, status, "OpenSub HTTP " + status);
                    _logger.Warn("STRM Guard: OpenSubtitles key {0} 返回 {1}，换下一把", ApiKeyPool.Mask(key), status);
                    continue;
                }

                return lastBody;
            }

            return lastBody;
        }

        private async Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken)
        {
            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = 60000,
                UserAgent = UserAgent,
                EnableHttpCompression = true
            };

            using (var response = await _governor.SendAsync(_http, options, "GET", cancellationToken).ConfigureAwait(false))
            {
                if (response == null || response.Content == null)
                {
                    return null;
                }

                using (var memory = new MemoryStream())
                {
                    await response.Content.CopyToAsync(memory).ConfigureAwait(false);
                    return memory.ToArray();
                }
            }
        }

        private T SafeDeserialize<T>(string body) where T : class
        {
            try
            {
                return _json.DeserializeFromString<T>(body);
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 字幕响应解析失败 - {0}", ex.Message);
                return null;
            }
        }
    }

    public sealed class SubtitleDownload
    {
        public byte[] Content { get; set; }
        public string FileName { get; set; }
        public string Language { get; set; }
        public string ReleaseName { get; set; }
    }

    public sealed class OsLoginRequest
    {
        public string username { get; set; }
        public string password { get; set; }
    }

    public sealed class OsLoginResponse
    {
        public string token { get; set; }
        public int status { get; set; }
    }

    public sealed class OsDownloadRequest
    {
        public int file_id { get; set; }
    }

    public sealed class OsDownloadResponse
    {
        public string link { get; set; }
        public string file_name { get; set; }
        public int remaining { get; set; }
        public int requests { get; set; }
    }

    public sealed class OsSearchResponse
    {
        public int total_count { get; set; }
        public List<OsSubtitleData> data { get; set; }
    }

    public sealed class OsSubtitleData
    {
        public string id { get; set; }
        public OsSubtitleAttributes attributes { get; set; }
    }

    public sealed class OsSubtitleAttributes
    {
        public string language { get; set; }
        public string release { get; set; }
        public int download_count { get; set; }
        public bool hearing_impaired { get; set; }
        public bool foreign_parts_only { get; set; }
        public bool machine_translated { get; set; }
        public List<OsSubtitleFile> files { get; set; }
        public List<OsFeatureDetail> feature_details { get; set; }
    }

    public sealed class OsSubtitleFile
    {
        public int file_id { get; set; }
        public string file_name { get; set; }
    }

    public sealed class OsFeatureDetail
    {
        public int feature_id { get; set; }
        public string title { get; set; }
        public int? year { get; set; }
        public int? season_number { get; set; }
        public int? episode_number { get; set; }
    }
}
