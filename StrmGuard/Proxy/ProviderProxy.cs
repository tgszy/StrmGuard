using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;

namespace StrmGuard.Proxy
{
    /// <summary>
    /// 把「代理服务器」的作用范围扩到 Emby 服务器自己的出站请求。
    ///
    /// 为什么必须这么做：Emby 内置的 TheMovieDb 元数据获取器用自己的 <see cref="IHttpClient"/> 直连
    /// api.themoviedb.org / image.tmdb.org。墙内直连不通时，日志里只会反复出现
    /// <c>Error App: Error in TheMovieDb</c>，条目拿不到简介/演员/海报 —— 这是「媒体库一张海报都没有」
    /// 的根因之一。插件自己的 OutboundProxy 管不到它，因为那是另一个 HttpClient 实例。
    ///
    /// 做法：用反射找到内置元数据获取器实例上的 <c>HttpClient</c> 字段，
    /// 把一个「遇到公网地址就走代理、遇到内网地址就直连」的装饰器塞进去。Emby 侧代码零改动，
    /// 元数据获取器仍以为自己拿的是原生 IHttpClient。元数据获取器实例分两处：
    ///   1. 容器里的导出（<c>ApplicationHost.GetExports&lt;IMetadataProvider|IImageProvider&gt;()</c>）；
    ///   2. ProviderManager 单例里真正干活的 <c>_metadataProviders</c> 数组 / <c>ImageProviders</c> 属性
    ///      —— 4.10.2 上两者可能不是同一批对象，所以两处都补。
    ///
    /// 作用范围：
    ///   - 全局模式（默认）：除内网/环回以外的所有 http(s) 出站请求都走代理；
    ///   - 白名单模式：只有名单里的域名走代理；
    ///   - 内网（<c>192.168.</c> / <c>10.</c> / <c>172.16-31</c> / <c>127.</c> / <c>localhost</c> / 无点主机名）
    ///     永远直连，所以 NAS、alist、Emby 自己的接口不会被绕远；
    ///   - **与播放链路无关**：播放地址仍是 strm 里的原始直链，插件不改写、不接管。
    /// </summary>
    public static class ProviderProxy
    {
        private const string TmdbProviderBaseTypeName = "MovieDbProviderBase";

        private static readonly string[] ExternalProviderHints =
        {
            TmdbProviderBaseTypeName, "OpenSubtitles", "Omdb", "TheTvdb", "Fanart"
        };

        private static readonly object Sync = new object();

        /// <summary>
        /// 被补丁过的实例 → 它原来的 IHttpClient（用于关掉代理时还原）。
        /// 0.1.31：key 换成弱引用。以前强引用 provider 实例，Emby 重建 provider（换库、重扫、重载插件）后
        /// 旧实例永远释放不掉，长跑内存缓慢爬升。
        /// </summary>
        private static readonly Dictionary<WeakKey, IHttpClient> Originals =
            new Dictionary<WeakKey, IHttpClient>();

        /// <summary>只按对象身份相等的弱引用 key。</summary>
        private sealed class WeakKey : IEquatable<WeakKey>
        {
            private readonly WeakReference _ref;
            private readonly int _hash;

            public WeakKey(object target)
            {
                _ref = new WeakReference(target);
                _hash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(target);
            }

            public object Target
            {
                get { return _ref.IsAlive ? _ref.Target : null; }
            }

            public bool Equals(WeakKey other)
            {
                if (other == null)
                {
                    return false;
                }

                var a = Target;
                var b = other.Target;
                if (a == null || b == null)
                {
                    return false;
                }

                return ReferenceEquals(a, b);
            }

            public override bool Equals(object obj)
            {
                return Equals(obj as WeakKey);
            }

            public override int GetHashCode()
            {
                return _hash;
            }
        }

        private static void PruneOriginals()
        {
            List<WeakKey> dead = null;
            foreach (var key in Originals.Keys)
            {
                if (key.Target == null)
                {
                    if (dead == null) { dead = new List<WeakKey>(); }
                    dead.Add(key);
                }
            }

            if (dead != null)
            {
                foreach (var key in dead)
                {
                    Originals.Remove(key);
                }
            }
        }

        private static void SetOriginal(object provider, IHttpClient client)
        {
            PruneOriginals();
            Originals[new WeakKey(provider)] = client;
        }

        private static int _patched;
        private static string _lastMessage = "";
        private static long _lastTicks;
        private static ILogger _logger;

        private static void LogInfo(string message)
        {
            var logger = _logger;
            if (logger != null)
            {
                try { logger.Info(message); } catch (Exception) { }
            }
        }

        private static void LogWarn(string message)
        {
            var logger = _logger;
            if (logger != null)
            {
                try { logger.Warn(message); } catch (Exception) { }
            }
        }

        private static void LogDebug(string message)
        {
            var logger = _logger;
            if (logger != null)
            {
                try { logger.Debug(message); } catch (Exception) { }
            }
        }

        public static int PatchedCount
        {
            get { lock (Sync) { return _patched; } }
        }

        public static string LastMessage
        {
            get { lock (Sync) { return _lastMessage; } }
        }

        public static DateTime? LastAppliedUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastTicks);
                return ticks <= 0 ? (DateTime?)null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        /// <summary>代理是否已配置（开关 + 地址都有效）。</summary>
        public static bool IsConfigured
        {
            get
            {
                var cfg = Plugin.Settings;
                return cfg != null && cfg.OutboundProxyEnabled && !string.IsNullOrWhiteSpace(cfg.OutboundProxyUrl);
            }
        }

        /// <summary>这个实例是不是我们已经包过的装饰器。</summary>
        public static bool IsWrapped(object httpClient)
        {
            return httpClient is HttpClientProxy;
        }

        /// <summary>
        /// 打补丁 / 取消补丁。host 或 manager 任一为 null 也能工作（只补能拿到的那部分）。
        /// 幂等：重复调用不会套第二层。
        /// </summary>
        public static void Apply(IApplicationHost host, IProviderManager providerManager, ILogger logger, string reason)
        {
            lock (Sync)
            {
                if (logger != null)
                {
                    _logger = logger;
                }

                try
                {
                    if (!IsConfigured)
                    {
                        var wasPatched = _patched;
                        UnpatchLocked(reason + "·代理关闭");

                        // 从来没有打过补丁时 UnpatchLocked 会走「Originals.Count == 0」提前返回、不写 message，
                        // 前端拿到的就是空字符串，用户点「应用」看起来像没反应。这里补一条明确的。
                        if (wasPatched == 0)
                        {
                            var cfg = Plugin.Settings;
                            var configuredUrl = cfg == null ? "" : (cfg.OutboundProxyUrl ?? "").Trim();

                            _lastMessage = string.IsNullOrEmpty(configuredUrl)
                                ? "未覆盖任何内置元数据获取器：局域网代理没有启用，代理地址也是空的。请先填代理地址、打开「启用局域网代理服务器」并保存，再点这里"
                                : "未覆盖任何内置元数据获取器：「启用局域网代理服务器」开关是关闭状态。请先打开这个开关并保存，再点这里";
                            _lastTicks = DateTime.UtcNow.Ticks;
                            LogWarn("STRM Guard: " + _lastMessage);
                        }

                        return;
                    }

                    var patched = new HashSet<object>();
                    var seen = 0;

                    // ── 1. 容器导出
                    if (host != null)
                    {
                        seen += PatchExports(host, patched);
                    }

                    // ── 2. ProviderManager 里真正干活的实例
                    if (providerManager != null)
                    {
                        seen += PatchManager(providerManager, patched);
                    }

                    // 同一批实例既在容器导出里、也在 ProviderManager 集合里，EMBY 的 DI 还会给两处各解析一份实例，
                    // 所以按「元数据获取器类型」去重计数 —— 用户看到的是「覆盖了 13 个元数据获取器」，不是 26 个实例
                    var distinctCount = patched.Select(p => p.GetType().Name).Distinct().Count();
                    _patched = distinctCount;
                    _lastTicks = DateTime.UtcNow.Ticks;
                    _lastMessage = string.Format("作用范围已覆盖 {0} 个内置元数据获取器（扫描 {1} 个，{2}）", distinctCount, seen, reason);
                    LogInfo("STRM Guard: " + _lastMessage);
                }
                catch (Exception ex)
                {
                    _lastMessage = "补丁失败：" + ex.Message;
                    LogWarn("STRM Guard: 内置元数据获取器代理补丁失败 - " + ex.Message);
                }
            }
        }

        /// <summary>开关变化后调用：关了就还原，开了就重新打。</summary>
        public static void Refresh(IApplicationHost host, IProviderManager providerManager, ILogger logger, string reason)
        {
            Apply(host, providerManager, logger, reason);
        }

        private static int PatchExports(IApplicationHost host, HashSet<object> patched)
        {
            var count = 0;
            try
            {
                foreach (var provider in host.GetExports<IMetadataProvider>().Cast<object>())
                {
                    count++;
                    TryPatch(provider, patched);
                }
            }
            catch (Exception ex)
            {
                LogDebug("STRM Guard: 读取元数据元数据获取器导出失败 - " + ex.Message);
            }

            try
            {
                foreach (var provider in host.GetExports<IImageProvider>().Cast<object>())
                {
                    count++;
                    TryPatch(provider, patched);
                }
            }
            catch (Exception ex)
            {
                LogDebug("STRM Guard: 读取图片元数据获取器导出失败 - " + ex.Message);
            }

            return count;
        }

        private static int PatchManager(IProviderManager manager, HashSet<object> patched)
        {
            var count = 0;
            try
            {
                var type = manager.GetType();

                var metadataField = EmbyCompat.FindField(type, "_metadataProviders");
                var imageProperty = EmbyCompat.FindProperty(type, "ImageProviders");

                count += PatchCollection(EmbyCompat.ReadField(manager, metadataField), patched);
                count += PatchCollection(EmbyCompat.ReadProperty(manager, imageProperty), patched);
            }
            catch (Exception ex)
            {
                LogDebug("STRM Guard: 读取 ProviderManager 失败 - " + ex.Message);
            }

            return count;
        }

        private static int PatchCollection(object providers, HashSet<object> patched)
        {
            if (providers == null)
            {
                return 0;
            }

            var count = 0;

            var array = providers as Array;
            if (array != null)
            {
                for (var i = 0; i < array.Length; i++)
                {
                    count++;
                    TryPatch(array.GetValue(i), patched);
                }

                return count;
            }

            var list = providers as IList;
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    count++;
                    TryPatch(list[i], patched);
                }
            }

            return count;
        }

        private static bool TryPatch(object provider, HashSet<object> patched)
        {
            if (provider == null || !IsExternalProvider(provider))
            {
                return false;
            }

            var field = FindHttpClientField(provider.GetType());
            if (field == null)
            {
                return false;
            }

            var current = field.GetValue(provider) as IHttpClient;
            if (current == null)
            {
                return false;
            }

            // 0.1.30：已经是我们包的实例 —— 也算「已覆盖」。
            // 以前这里返回 false，用户第二次点「应用」看到「覆盖 0 个」，以为代理失效了。
            if (IsWrapped(current))
            {
                lock (patched)
                {
                    patched.Add(provider);
                }
                return true;
            }

            field.SetValue(provider, new HttpClientProxy(current));
            SetOriginal(provider, current);
            lock (patched)
            {
                patched.Add(provider);
            }
            return true;
        }

        private static void UnpatchLocked(string reason)
        {
            PruneOriginals();
            if (Originals.Count == 0)
            {
                _patched = 0;
                return;
            }

            var restored = 0;
            foreach (var pair in Originals.ToList())
            {
                try
                {
                    var provider = pair.Key.Target;
                    if (provider == null)
                    {
                        continue;
                    }

                    var field = FindHttpClientField(provider.GetType());
                    if (field != null)
                    {
                        field.SetValue(provider, pair.Value);
                        restored++;
                    }
                }
                catch (Exception)
                {
                }
            }

            Originals.Clear();
            _patched = 0;
            _lastTicks = DateTime.UtcNow.Ticks;
            _lastMessage = string.Format("已还原 {0} 个内置元数据获取器为直连（{1}）", restored, reason);
            LogInfo("STRM Guard: " + _lastMessage);
        }

        private static bool IsExternalProvider(object provider)
        {
            for (var type = provider.GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                var name = type.Name;
                foreach (var hint in ExternalProviderHints)
                {
                    if (name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static FieldInfo FindHttpClientField(Type providerType)
        {
            for (var type = providerType; type != null && type != typeof(object); type = type.BaseType)
            {
                var field = EmbyCompat.FindField(type, "HttpClient", true);

                if (field != null && typeof(IHttpClient).IsAssignableFrom(field.FieldType))
                {
                    return field;
                }
            }

            return null;
        }

        /// <summary>给状态接口用。</summary>
        public static object Snapshot()
        {
            var cfg = Plugin.Settings;
            return new
            {
                enabled = cfg != null && cfg.OutboundProxyEnabled,
                url = cfg == null ? "" : cfg.OutboundProxyUrl,
                mode = cfg == null ? "" : cfg.OutboundProxyMode,
                patched = PatchedCount,
                message = LastMessage,
                lastAppliedUtc = LastAppliedUtc.HasValue ? LastAppliedUtc.Value.ToString("o") : ""
            };
        }

        internal static string TempFolder
        {
            get
            {
                var folder = Path.Combine(Path.GetTempPath(), "strmguard");
                try
                {
                    Directory.CreateDirectory(folder);

                    // 顺手清掉两小时前的临时图片，避免 GetTempFile 路径长期堆积
                    foreach (var file in Directory.GetFiles(folder, "*.tmp"))
                    {
                        try
                        {
                            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(2))
                            {
                                File.Delete(file);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (Exception)
                {
                }

                return folder;
            }
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();

            public new bool Equals(object x, object y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(object obj)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
            }
        }

        /// <summary>
        /// 装饰器：公网请求走代理（复用 OutboundProxy 的 HttpClient 池），内网请求原样转给 Emby 的实现。
        /// </summary>
        internal sealed class HttpClientProxy : IHttpClient
        {
            private readonly IHttpClient _inner;

            public HttpClientProxy(IHttpClient inner)
            {
                _inner = inner;
            }

            public Task<HttpResponseInfo> GetResponse(HttpRequestOptions options)
            {
                return UseProxy(options) ? SendAsync(options, "GET", false) : _inner.GetResponse(options);
            }

            public Task<Stream> Get(HttpRequestOptions options)
            {
                if (!UseProxy(options))
                {
                    return _inner.Get(options);
                }

                return GetStreamAsync(options);
            }

            public Task<HttpResponseInfo> SendAsync(HttpRequestOptions options, string httpMethod)
            {
                return UseProxy(options) ? SendAsync(options, httpMethod, false) : _inner.SendAsync(options, httpMethod);
            }

            public Task<HttpResponseInfo> Post(HttpRequestOptions options)
            {
                return UseProxy(options) ? SendAsync(options, "POST", false) : _inner.Post(options);
            }

            public Task<string> GetTempFile(HttpRequestOptions options)
            {
                return UseProxy(options) ? GetTempFileCoreAsync(options) : _inner.GetTempFile(options);
            }

            public Task<HttpResponseInfo> GetTempFileResponse(HttpRequestOptions options)
            {
                return UseProxy(options) ? SendAsync(options, "GET", true) : _inner.GetTempFileResponse(options);
            }

            public IDisposable GetConnectionContext(HttpRequestOptions options)
            {
                return _inner.GetConnectionContext(options);
            }

            private static bool UseProxy(HttpRequestOptions options)
            {
                return options != null && OutboundProxy.ShouldProxy(options.Url);
            }

            private static async Task<Stream> GetStreamAsync(HttpRequestOptions options)
            {
                var response = await SendAsync(options, "GET", false).ConfigureAwait(false);
                return response == null ? null : response.Content;
            }

            private static async Task<string> GetTempFileCoreAsync(HttpRequestOptions options)
            {
                var response = await SendAsync(options, "GET", true).ConfigureAwait(false);
                return response == null ? null : response.TempFilePath;
            }

            private static async Task<HttpResponseInfo> SendAsync(HttpRequestOptions options, string method, bool toTempFile)
            {
                var proxyUrl = Plugin.Settings == null ? "" : Plugin.Settings.OutboundProxyUrl;
                var client = OutboundProxy.GetClient(proxyUrl);

                using (var request = new HttpRequestMessage(
                    new HttpMethod(string.IsNullOrWhiteSpace(method) ? "GET" : method.ToUpperInvariant()),
                    options.Url))
                {
                    if (!string.IsNullOrWhiteSpace(options.UserAgent))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);
                    }

                    if (!string.IsNullOrWhiteSpace(options.AcceptHeader))
                    {
                        request.Headers.TryAddWithoutValidation("Accept", options.AcceptHeader);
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
                        var bytes = Encoding.UTF8.GetBytes(options.RequestContent.ToString());
                        request.Content = new ByteArrayContent(bytes);
                        if (!string.IsNullOrWhiteSpace(options.RequestContentType))
                        {
                            request.Content.Headers.TryAddWithoutValidation("Content-Type", options.RequestContentType);
                        }
                    }

                    var timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : 30000;

                    // 0.1.30：把调用方的 CancellationToken 串进来（以前自建 CTS 完全无视取消，
                    // 任务被停止时请求还在跑；超时也只靠固定值）
                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken))
                    {
                        timeoutCts.CancelAfter(timeoutMs);

                        using (var response = await client
                            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                            .ConfigureAwait(false))
                        {
                        var buffer = new MemoryStream();
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            await stream.CopyToAsync(buffer, 81920).ConfigureAwait(false);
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

                        var result = new HttpResponseInfo
                        {
                            StatusCode = response.StatusCode,
                            ContentLength = buffer.Length,
                            ContentType = response.Content.Headers.ContentType == null
                                ? null
                                : response.Content.Headers.ContentType.ToString(),
                            ResponseUrl = options.Url,
                            Headers = headers
                        };

                        if (toTempFile)
                        {
                            var path = Path.Combine(TempFolder, Guid.NewGuid().ToString("N") + ".tmp");
                            File.WriteAllBytes(path, buffer.ToArray());
                            result.TempFilePath = path;
                            buffer.Dispose();
                        }
                        else
                        {
                            result.Content = buffer;
                        }

                        return result;
                        }
                    }
                }
            }
        }
    }
}



