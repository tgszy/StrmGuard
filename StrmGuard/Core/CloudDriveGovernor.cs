using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using StrmGuard.Proxy;

namespace StrmGuard.Core
{
    /// <summary>
    /// 网盘风控闸门：插件里所有对外 HTTP 请求都必须从这里走。
    /// 三道保险：
    ///   1) 单域名最小请求间隔（不打突发，避免触发"短时间高频"规则）；
    ///   2) 单域名并发上限（避免同 IP 多线程并发被抓）；
    ///   3) 熔断器（连续 403/429/5xx 直接停止访问该域名一段时间）。
    /// </summary>
    public sealed class CloudDriveGovernor
    {
        private sealed class HostState
        {
            public readonly object Sync = new object();
            public SemaphoreSlim Concurrency;
            public int ConcurrencyCapacity;
            public int LimitPerMinute;
            public long LastRequestTicks;
            public int ConsecutiveFailures;
            public long CooldownUntilTicks;
            public long TotalRequests;
            public long TotalProxied;
            public long TotalFailures;
            public long TotalTrips;
            public string LastError = "";
        }

        private readonly Dictionary<string, HostState> _hosts =
            new Dictionary<string, HostState>(StringComparer.OrdinalIgnoreCase);

        private readonly ILogger _logger;

        public CloudDriveGovernor(ILogger logger)
        {
            _logger = logger;
        }

        private PluginConfiguration Cfg
        {
            get { return Plugin.Settings; }
        }

        public static string HostOf(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return "unknown";
            }

            Uri uri;
            if (Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return uri.Host.ToLowerInvariant();
            }

            return "unknown";
        }

        private bool IsStrictHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host) || host == "unknown")
            {
                return false;
            }

            var raw = Cfg.StrictHosts;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            foreach (var piece in raw.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = piece.Trim().ToLowerInvariant();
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

        private HostState GetState(string host)
        {
            lock (_hosts)
            {
                HostState state;
                if (_hosts.TryGetValue(host, out state))
                {
                    return state;
                }

                var limit = IsStrictHost(host) ? Cfg.StrictHostRequestsPerMinute : Cfg.PerHostRequestsPerMinute;
                if (limit < 1)
                {
                    limit = 1;
                }

                var concurrency = Cfg.PerHostConcurrency;
                if (concurrency < 1)
                {
                    concurrency = 1;
                }

                state = new HostState
                {
                    LimitPerMinute = limit,
                    ConcurrencyCapacity = concurrency,
                    Concurrency = new SemaphoreSlim(concurrency, concurrency)
                };

                _hosts[host] = state;
                return state;
            }
        }

        /// <summary>
        /// 统一出口。注意：options.CancellationToken 会被这里覆盖成传入的 ct。
        /// </summary>
        public async Task<HttpResponseInfo> SendAsync(
            IHttpClient http,
            HttpRequestOptions options,
            string method,
            CancellationToken cancellationToken)
        {
            if (http == null)
            {
                throw new ArgumentNullException("http");
            }

            if (options == null)
            {
                throw new ArgumentNullException("options");
            }

            var host = HostOf(options.Url);
            var state = GetState(host);
            var proxied = OutboundProxy.ShouldProxy(options.Url);

            await AcquireAsync(host, state, cancellationToken).ConfigureAwait(false);

            try
            {
                options.CancellationToken = cancellationToken;
                if (options.TimeoutMs <= 0)
                {
                    options.TimeoutMs = Cfg.RequestTimeoutMs;
                }

                Interlocked.Increment(ref state.TotalRequests);
                if (proxied)
                {
                    Interlocked.Increment(ref state.TotalProxied);
                }

                lock (state.Sync)
                {
                    state.LastRequestTicks = DateTime.UtcNow.Ticks;
                }

                // 出站代理只在这里分流：限速、熔断、失败计数对两条路径完全一致
                var response = proxied
                    ? await OutboundProxy.SendAsync(options, method, cancellationToken).ConfigureAwait(false)
                    : await http.SendAsync(options, method).ConfigureAwait(false);
                JudgeResponse(host, state, response);
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RegisterFailure(host, state, ex.Message);
                throw;
            }
            finally
            {
                state.Concurrency.Release();
            }
        }

        private async Task AcquireAsync(string host, HostState state, CancellationToken cancellationToken)
        {
            // 熔断期内直接拒绝，让调用方跳过这个条目，而不是把请求打进去把账号打死
            var cooldownUntil = Interlocked.Read(ref state.CooldownUntilTicks);
            if (cooldownUntil > DateTime.UtcNow.Ticks)
            {
                var left = TimeSpan.FromTicks(cooldownUntil - DateTime.UtcNow.Ticks);
                throw new RiskControlException(string.Format(
                    "域名 {0} 处于熔断冷静期，剩余 {1:F0} 秒", host, left.TotalSeconds));
            }

            await state.Concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);

            // 单域名最小请求间隔
            var limit = state.LimitPerMinute < 1 ? 1 : state.LimitPerMinute;
            var minIntervalMs = (int)Math.Ceiling(60000.0 / limit);

            long lastTicks;
            lock (state.Sync)
            {
                lastTicks = state.LastRequestTicks;
            }

            if (lastTicks > 0)
            {
                var elapsedMs = (DateTime.UtcNow.Ticks - lastTicks) / TimeSpan.TicksPerMillisecond;
                var waitMs = minIntervalMs - elapsedMs;
                if (waitMs > 0)
                {
                    await Task.Delay((int)waitMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private void JudgeResponse(string host, HostState state, HttpResponseInfo response)
        {
            if (response == null)
            {
                RegisterFailure(host, state, "空响应");
                return;
            }

            var code = (int)response.StatusCode;

            // 403/429/503 在网盘侧几乎等价于"你被风控盯上了"
            if (code == 403 || code == 429 || code == 503)
            {
                RegisterFailure(host, state, "HTTP " + code);
                return;
            }

            if (code >= 500)
            {
                RegisterFailure(host, state, "HTTP " + code);
                return;
            }

            lock (state.Sync)
            {
                state.ConsecutiveFailures = 0;
            }
        }

        private void RegisterFailure(string host, HostState state, string message)
        {
            Interlocked.Increment(ref state.TotalFailures);

            int trips = 0;
            lock (state.Sync)
            {
                state.ConsecutiveFailures++;
                state.LastError = message ?? "";

                var threshold = Cfg.BreakerFailureThreshold;
                if (threshold < 1)
                {
                    threshold = 1;
                }

                if (state.ConsecutiveFailures >= threshold)
                {
                    var cooldown = Cfg.BreakerCooldownSeconds;
                    if (cooldown < 10)
                    {
                        cooldown = 10;
                    }

                    state.CooldownUntilTicks = DateTime.UtcNow.AddSeconds(cooldown).Ticks;
                    state.ConsecutiveFailures = 0;
                    state.TotalTrips++;
                    trips = cooldown;
                }
            }

            if (trips > 0)
            {
                _logger.Warn("STRM Guard: 域名 {0} 连续失败，熔断 {1} 秒（最后错误：{2}）", host, trips, message);
            }
        }

        public void ReportFailure(string host, string message)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return;
            }

            RegisterFailure(host, GetState(host), message);
        }

        public List<HostStatInfo> Snapshot()
        {
            var list = new List<HostStatInfo>();
            lock (_hosts)
            {
                foreach (var pair in _hosts.OrderByDescending(p => p.Value.TotalRequests))
                {
                    var state = pair.Value;
                    var cooldownUntil = Interlocked.Read(ref state.CooldownUntilTicks);
                    var remaining = cooldownUntil > DateTime.UtcNow.Ticks
                        ? (long)(TimeSpan.FromTicks(cooldownUntil - DateTime.UtcNow.Ticks).TotalSeconds)
                        : 0;

                    list.Add(new HostStatInfo
                    {
                        Host = pair.Key,
                        LimitPerMinute = state.LimitPerMinute,
                        Requests = Interlocked.Read(ref state.TotalRequests),
                        Proxied = Interlocked.Read(ref state.TotalProxied),
                        Failures = Interlocked.Read(ref state.TotalFailures),
                        BreakerTrips = Interlocked.Read(ref state.TotalTrips),
                        CooldownRemainingSeconds = remaining,
                        LastError = state.LastError
                    });
                }
            }

            return list;
        }

        public void ResetBreakers()
        {
            lock (_hosts)
            {
                foreach (var state in _hosts.Values)
                {
                    Interlocked.Exchange(ref state.CooldownUntilTicks, 0);
                    lock (state.Sync)
                    {
                        state.ConsecutiveFailures = 0;
                    }
                }
            }
        }
    }

    public sealed class HostStatInfo
    {
        public string Host { get; set; }
        public int LimitPerMinute { get; set; }
        public long Requests { get; set; }
        /// <summary>其中有多少次走了局域网出站代理（刮削/字幕专用）。</summary>
        public long Proxied { get; set; }
        public long Failures { get; set; }
        public long BreakerTrips { get; set; }
        public long CooldownRemainingSeconds { get; set; }
        public string LastError { get; set; }
    }

    /// <summary>熔断期内的主动拒绝，调用方应当跳过该条目而不是重试。</summary>
    public class RiskControlException : Exception
    {
        public RiskControlException(string message) : base(message)
        {
        }
    }
}
