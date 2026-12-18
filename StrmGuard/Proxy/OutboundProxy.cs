using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;

namespace StrmGuard.Proxy
{
    /// <summary>
    /// 出站代理：给插件自己访问外网用（刮削 / 字幕 / 补图 / 探测），
    /// 被 ProviderProxy 接管的 Emby 内置元数据获取器也复用这里的客户端池。
    /// 绝不参与播放链路 —— 播放地址始终是 strm 里那条原始直链，插件不再改写它。
    ///
    /// 为什么要有它：TMDB、OpenSubtitles、OMDb、Fanart、豆瓣 这些站点在没有出网能力的机器上
    /// 必须借局域网里已有的代理（例如 clash 的 192.168.0.111:20171）才能拉到数据；
    /// 而网盘直链、Emby 自己的接口都在内网，走代理反而绕远甚至不通，所以按域名分流。
    ///
    /// 实现要点：
    ///   - 插件自己的请求都经 CloudDriveGovernor 这一个出口，所以域名限速 / 熔断对它生效；
    ///   - Emby 内置元数据获取器的请求由 ProviderProxy 直接调本类，只接管代理、不计入域名限速，
    ///     避免把原生刮削一起拖慢；
    ///   - 内网与环回地址永远直连（`192.168.*`、`10.*`、`127.*`、`localhost`、无点主机名）；
    ///   - 代理客户端按代理地址缓存，改配置后自动重建；
    ///   - 只支持 HTTP 代理（CONNECT 也能走 https）。clash/v2ray 的 mixed 端口用 `http://` 前缀即可。
    /// </summary>
    public static class OutboundProxy
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, HttpClient> Clients =
            new Dictionary<string, HttpClient>(StringComparer.OrdinalIgnoreCase);

        /// <summary>每个池化客户端的最后使用时间，用来淘汰最久没用的那个。</summary>
        private static readonly Dictionary<string, long> ClientUsed =
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 同时保留的客户端上限。以前只加不减：每换一次代理地址就多一个 HttpClient，
        /// 旧连接池既不回收也不 Dispose，改几次配置就攒一堆。
        /// </summary>
        private const int MaxClients = 4;

        /// <summary>单个响应体上限：超过就中止，避免被异常大的响应把内存吃满。</summary>
        private const long MaxResponseBytes = 32L * 1024 * 1024;

        private static PluginConfiguration Cfg
        {
            get { return Plugin.Settings; }
        }

        /// <summary>这条 URL 要不要走代理。</summary>
        public static bool ShouldProxy(string url)
        {
            var cfg = Cfg;
            if (cfg == null || !cfg.OutboundProxyEnabled)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(cfg.OutboundProxyUrl))
            {
                return false;
            }

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return false;
            }

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            var host = (uri.Host ?? string.Empty).ToLowerInvariant();
            if (IsLocal(host))
            {
                return false;
            }

            var mode = (cfg.OutboundProxyMode ?? "whitelist").Trim().ToLowerInvariant();
            if (mode == "all")
            {
                return true;
            }

            return Matches(cfg.OutboundProxyHosts, host);
        }

        /// <summary>
        /// 把用户填的代理地址规范成 Uri 能吃的形式。
        /// 「192.168.0.111:20171」这种漏写 scheme 的写法，以前 new Uri() 直接抛
        /// Invalid URI: The URI scheme is not valid.，测试按钮就报「不可用」——
        /// 用户看到的是代理不通，其实是自己少打了 http://（0.1.29 修）。
        /// 返回 "" = 没填；返回 null = 认不出来，原因在 error 里。
        /// </summary>
        public static string Normalize(string proxyUrl, out string error)
        {
            error = null;
            var raw = (proxyUrl ?? "").Trim();
            if (raw.Length == 0)
            {
                return "";
            }

            if (raw.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                raw = "http://" + raw;
            }

            var scheme = "";
            var idx = raw.IndexOf("://", StringComparison.Ordinal);
            if (idx > 0)
            {
                scheme = raw.Substring(0, idx).ToLowerInvariant();
            }

            if (scheme == "socks" || scheme == "socks5" || scheme == "socks5h")
            {
                error = "只支持 HTTP 代理（clash/v2ray 的 mixed 或 http 端口，写成 http://IP:端口）；socks 端口请改填它的 http 端口";
                return null;
            }

            Uri uri;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
            {
                error = "地址格式不认识，应形如 http://192.168.0.111:20171";
                return null;
            }

            return uri.GetLeftPart(UriPartial.Authority);
        }

        /// <summary>按配置生成（或复用）直连/代理的 HttpClient。</summary>
        public static HttpClient GetClient(string proxyUrl)
        {
            string normalizeError;
            var normalized = Normalize(proxyUrl, out normalizeError);
            if (normalized == null)
            {
                throw new InvalidOperationException(normalizeError);
            }

            var key = string.IsNullOrWhiteSpace(normalized) ? "__direct__" : normalized.Trim();

            lock (Sync)
            {
                HttpClient client;
                if (Clients.TryGetValue(key, out client))
                {
                    ClientUsed[key] = DateTime.UtcNow.Ticks;
                    return client;
                }

                if (Clients.Count >= MaxClients)
                {
                    EvictLeastUsed();
                }

                var handler = new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    AllowAutoRedirect = true,
                    MaxAutomaticRedirections = 5
                };

                if (key != "__direct__")
                {
                    handler.UseProxy = true;
                    handler.Proxy = new WebProxy(new Uri(key), false);
                }
                else
                {
                    handler.UseProxy = false;
                }

                client = new HttpClient(handler)
                {
                    // 单请求超时由下面的 CancellationToken 控制，这里给一个兜底上限
                    Timeout = TimeSpan.FromMinutes(5)
                };

                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate");
                Clients[key] = client;
                ClientUsed[key] = DateTime.UtcNow.Ticks;
                return client;
            }
        }

        /// <summary>淘汰最久未使用的客户端（调用方已持有 Sync 锁）。</summary>
        private static void EvictLeastUsed()
        {
            string oldestKey = null;
            long oldest = long.MaxValue;
            foreach (var pair in ClientUsed)
            {
                if (pair.Value < oldest)
                {
                    oldest = pair.Value;
                    oldestKey = pair.Key;
                }
            }

            if (oldestKey == null)
            {
                return;
            }

            HttpClient stale;
            if (Clients.TryGetValue(oldestKey, out stale))
            {
                try
                {
                    stale.Dispose();
                }
                catch (Exception)
                {
                    // 已经 Dispose 过或连接已断，忽略
                }
            }

            Clients.Remove(oldestKey);
            ClientUsed.Remove(oldestKey);
        }

        /// <summary>
        /// 走代理发一次请求，返回和 Emby IHttpClient 同形状的 HttpResponseInfo。
        /// 内容会被完整读进内存（刮削响应都是几十 KB，图片几百 KB），调用方按老习惯 Dispose 即可。
        /// </summary>
        public static async Task<HttpResponseInfo> SendAsync(
            HttpRequestOptions options,
            string method,
            CancellationToken cancellationToken)
        {
            if (options == null)
            {
                throw new ArgumentNullException("options");
            }

            var proxyUrl = (Cfg == null ? null : Cfg.OutboundProxyUrl) ?? string.Empty;
            var client = GetClient(proxyUrl);

            using (var request = new HttpRequestMessage(new HttpMethod(string.IsNullOrWhiteSpace(method) ? "GET" : method.ToUpperInvariant()), options.Url))
            {
                if (!string.IsNullOrWhiteSpace(options.UserAgent))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);
                }

                if (!string.IsNullOrWhiteSpace(options.AcceptHeader))
                {
                    request.Headers.TryAddWithoutValidation("Accept", options.AcceptHeader);
                }

                if (!string.IsNullOrWhiteSpace(options.Referer))
                {
                    request.Headers.TryAddWithoutValidation("Referer", options.Referer);
                }

                if (options.RequestHeaders != null)
                {
                    foreach (var pair in options.RequestHeaders)
                    {
                        if (string.IsNullOrWhiteSpace(pair.Key))
                        {
                            continue;
                        }

                        request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                    }
                }

                if (options.RequestHttpContent != null)
                {
                    request.Content = options.RequestHttpContent;
                }
                else if (options.RequestContent.Length > 0)
                {
                    // Emby 的 RequestContent 是 ReadOnlyMemory<char>，不是 byte[]
                    var bytes = Encoding.UTF8.GetBytes(options.RequestContent.ToString());
                    request.Content = new ByteArrayContent(bytes);
                    if (!string.IsNullOrWhiteSpace(options.RequestContentType))
                    {
                        request.Content.Headers.TryAddWithoutValidation("Content-Type", options.RequestContentType);
                    }
                }

                var timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : 30000;
                using (var timeoutCts = new CancellationTokenSource(timeoutMs))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
                {
                    using (var response = await client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                        .ConfigureAwait(false))
                    {
                        var buffer = new MemoryStream();
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            // 边读边计数：正常刮削响应几十 KB、图片几百 KB，
                            // 一旦对方返回超大内容（错误页、被劫持的响应）就立刻中止，不再无上限往内存里灌。
                            var chunk = new byte[81920];
                            long total = 0;
                            while (true)
                            {
                                var read = await stream.ReadAsync(chunk, 0, chunk.Length, linked.Token).ConfigureAwait(false);
                                if (read <= 0)
                                {
                                    break;
                                }

                                total += read;
                                if (total > MaxResponseBytes)
                                {
                                    throw new InvalidOperationException(
                                        string.Format("响应体超过 {0} MB 上限，已中止（{1}）", MaxResponseBytes / 1024 / 1024, options.Url));
                                }

                                buffer.Write(chunk, 0, read);
                            }
                        }

                        buffer.Position = 0;

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var header in response.Headers)
                        {
                            headers[header.Key] = string.Join(",", header.Value);
                        }

                        foreach (var header in response.Content.Headers)
                        {
                            headers[header.Key] = string.Join(",", header.Value);
                        }

                        return new HttpResponseInfo
                        {
                            StatusCode = response.StatusCode,
                            Content = buffer,
                            ContentLength = buffer.Length,
                            ContentType = response.Content.Headers.ContentType == null
                                ? null
                                : response.Content.Headers.ContentType.ToString(),
                            ResponseUrl = response.RequestMessage == null || response.RequestMessage.RequestUri == null
                                ? options.Url
                                : response.RequestMessage.RequestUri.ToString(),
                            Headers = headers
                        };
                    }
                }
            }
        }

        /// <summary>内网 / 环回 / 单段主机名一律直连。</summary>
        private static bool IsLocal(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return true;
            }

            if (host == "localhost" || host == "::1" || host == "[::1]")
            {
                return true;
            }

            if (host.IndexOf('.') < 0)
            {
                return true;
            }

            if (host.StartsWith("127.") || host.StartsWith("10.") ||
                host.StartsWith("192.168.") || host.StartsWith("169.254.") ||
                host.EndsWith(".local"))
            {
                return true;
            }

            if (host.StartsWith("172."))
            {
                // 172.16.0.0 – 172.31.255.255
                var parts = host.Split('.');
                int second;
                if (parts.Length > 1 && int.TryParse(parts[1], out second) && second >= 16 && second <= 31)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Matches(string rawList, string host)
        {
            if (string.IsNullOrWhiteSpace(rawList))
            {
                return false;
            }

            foreach (var piece in rawList.Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = piece.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (token.Length == 0)
                {
                    continue;
                }

                if (host.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>配置里是否已填代理地址（给状态接口和页面提示用）。</summary>
        public static bool Configured
        {
            get
            {
                var cfg = Cfg;
                return cfg != null && !string.IsNullOrWhiteSpace(cfg.OutboundProxyUrl);
            }
        }
    }
}
