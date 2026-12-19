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
    ///
    /// 0.1.31 修复三处：
    ///   - 并发额度泄漏：以前 WaitAsync 成功后若等间隔阶段被取消，额度永远不归还（PerHostConcurrency=1 时该域名直接卡死）；
    ///   - 限速热生效：以前 LimitPerMinute / 并发上限只在第一次见到该域名时读，页面上改了参数不生效；
    ///   - 间隔竞争：并发请求会同时读到同一个"上次请求时间"一起发出，最小间隔形同虚设。改为按槽位预留。
    /// </summary>
    public sealed class CloudDriveGovernor
    {
        private sealed class HostState
        {
            public readonly object Sync = new object();
            public SemaphoreSlim Concurrency;
            public int ConcurrencyCapacity;
            public int LimitPerMinute;

            /// <summary>下一个可以发出的时间点（不是"上次发出的时间"）——并发请求靠它排队。</summary>
            public long NextSlotTicks;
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

        /// <summary>本轮计数的起点（进程启动时间或上次「清空计数」的时间），用来在页面上标统计范围。</summary>
        private long _statsStartTicks = DateTime.UtcNow.Ticks;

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

        private int ResolveLimit(string host)
        {
            var cfg = Cfg;
            var limit = IsStrictHost(host) ? cfg.StrictHostRequestsPerMinute : cfg.PerHostRequestsPerMinute;
            return limit < 1 ? 1 : limit;
        }

        private int ResolveConcurrency()
        {
            var concurrency = Cfg.PerHostConcurrency;
            return concurrency < 1 ? 1 : concurrency;
        }

        private HostState GetState(string host)
        {
            var limit = ResolveLimit(host);
            var concurrency = ResolveConcurrency();

            lock (_hosts)
            {
                HostState state;
                if (!_hosts.TryGetValue(host, out state))
                {
                    state = new HostState
                    {
                        LimitPerMinute = limit,
                        ConcurrencyCapacity = concurrency,
                        Concurrency = new SemaphoreSlim(concurrency, concurrency)
                    };

                    _hosts[host] = state;
                    return state;
                }

                // 0.1.31：每次取状态时对齐当前配置，页面上改完参数立刻生效，不用重启 Emby
                if (state.LimitPerMinute != limit)
                {
                    lock (state.Sync)
                    {
                        state.LimitPerMinute = limit;
                    }
                }

                if (state.ConcurrencyCapacity != concurrency)
                {
                    lock (state.Sync)
                    {
                        state.ConcurrencyCapacity = concurrency;
                        // SemaphoreSlim 的容量不可变，只能换实例；旧实例由正在持有它的请求在 finally 里归还，不会串账
                        state.Concurrency = new SemaphoreSlim(concurrency, concurrency);
                    }

                    _logger.Info("STRM Guard: 域名 {0} 并发上限已更新为 {1}（配置热生效）", host, concurrency);
                }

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

            // 返回的是本次真正占用的信号量实例：配置热更新后 state.Concurrency 会换成新实例，
            // 用返回值去 Release 才不会把旧实例的额度记到新实例头上。
            var lease = await AcquireAsync(host, state, cancellationToken).ConfigureAwait(false);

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
                lease.Release();
            }
        }

        private async Task<SemaphoreSlim> AcquireAsync(string host, HostState state, CancellationToken cancellationToken)
        {
            // 熔断期内直接拒绝，让调用方跳过这个条目，而不是把请求打进去把账号打死
            var cooldownUntil = Interlocked.Read(ref state.CooldownUntilTicks);
            if (cooldownUntil > DateTime.UtcNow.Ticks)
            {
                var left = TimeSpan.FromTicks(cooldownUntil - DateTime.UtcNow.Ticks);
                throw new RiskControlException(string.Format(
                    "域名 {0} 处于熔断冷静期，剩余 {1:F0} 秒", host, left.TotalSeconds));
            }

            var lease = state.Concurrency;
            await lease.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                int limit;
                long slot;
                lock (state.Sync)
                {
                    limit = state.LimitPerMinute < 1 ? 1 : state.LimitPerMinute;

                    // 按槽位预留：谁先拿到锁谁先占时间点，并发请求自然排成一条线
                    var minIntervalTicks = (long)Math.Ceiling(60000.0 / limit) * TimeSpan.TicksPerMillisecond;
                    var now = DateTime.UtcNow.Ticks;
                    var next = state.NextSlotTicks + minIntervalTicks;
                    slot = next > now ? next : now;
                    state.NextSlotTicks = slot;
                }

                var waitMs = (slot - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerMillisecond;
                if (waitMs > 0)
                {
                    await Task.Delay((int)waitMs, cancellationToken).ConfigureAwait(false);
                }

                return lease;
            }
            catch
            {
                // 0.1.31：等间隔期间被取消（关服务、任务停止）必须归还额度，否则该域名永久卡住
                lease.Release();
                throw;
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
            // 锁内只做拷贝，排序放到锁外（域名多时别把请求线程堵在 LINQ 上）
            List<KeyValuePair<string, HostState>> pairs;
            lock (_hosts)
            {
                pairs = _hosts.ToList();
            }

            var list = new List<HostStatInfo>();
            foreach (var pair in pairs.OrderByDescending(p => Interlocked.Read(ref p.Value.TotalRequests)))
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

        /// <summary>本轮计数的起始时间（进程启动或上次清空）。</summary>
        public DateTime StatsStartedUtc
        {
            get { return new DateTime(Interlocked.Read(ref _statsStartTicks), DateTimeKind.Utc); }
        }

        /// <summary>
        /// 清空每个域名的发起/经代理/失败/熔断次数，并把本轮起点拨到现在。
        /// 顺带把冷静期与连续失败数一起放行 —— 页面上的「清空计数」是给人看的统计归零，
        /// 但留着旧的冷静期会让计数归零后依旧全拒，反而更难排查，所以一并清掉。
        /// </summary>
        public int ResetCounters()
        {
            var now = DateTime.UtcNow.Ticks;
            var cleared = 0;

            lock (_hosts)
            {
                foreach (var state in _hosts.Values)
                {
                    Interlocked.Exchange(ref state.TotalRequests, 0);
                    Interlocked.Exchange(ref state.TotalProxied, 0);
                    Interlocked.Exchange(ref state.TotalFailures, 0);
                    Interlocked.Exchange(ref state.TotalTrips, 0);
                    Interlocked.Exchange(ref state.CooldownUntilTicks, 0);

                    lock (state.Sync)
                    {
                        state.ConsecutiveFailures = 0;
                        state.LastError = "";
                    }

                    cleared++;
                }
            }

            Interlocked.Exchange(ref _statsStartTicks, now);
            return cleared;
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
