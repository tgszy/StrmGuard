using System;
using System.Collections.Generic;
using System.Linq;

namespace StrmGuard.Core
{
    /// <summary>
    /// API Key 账号池（0.1.19）：同一家服务可以配多把 key，请求时轮询使用，
    /// 某把被判失效 / 超额就进冷却，自动换下一把。这样多家 key 的配额是叠加的。
    ///
    /// 只负责「选哪把 key」和「记状态」，不负责发请求 —— 发请求仍由各客户端走 Governor。
    /// 未启用账号池时，行为与旧版完全一致（只用主 key，不轮询）。
    /// </summary>
    public static class ApiKeyPool
    {
        public const string TmdbSource = "tmdb";
        public const string OpenSubtitlesSource = "opensubtitles";
        public const string FanartSource = "fanart";
        public const string OmdbSource = "omdb";

        /// <summary>key 失效（401）：key 被删或填错，重试没意义，冷却 6 小时。</summary>
        private const int CooldownUnauthorizedSeconds = 6 * 3600;

        /// <summary>被拒绝（403）：多半是权限/未登录/风控，冷却 30 分钟。</summary>
        private const int CooldownForbiddenSeconds = 30 * 60;

        /// <summary>超额（429）：配额打满，冷却 2 分钟就够（TMDB 按秒、OpenSub 按天，都能靠换 key 绕开）。</summary>
        private const int CooldownRateLimitedSeconds = 120;

        internal sealed class KeyState
        {
            public long CooldownUntilTicks;
            public int Failures;
            public long Uses;
            public int LastStatus;
            public string LastError = "";
        }

        internal sealed class PoolState
        {
            public readonly object Sync = new object();
            public int Index;
            public string Signature = "";
            public readonly Dictionary<string, KeyState> Keys =
                new Dictionary<string, KeyState>(StringComparer.Ordinal);
        }

        private static readonly Dictionary<string, PoolState> Pools =
            new Dictionary<string, PoolState>(StringComparer.OrdinalIgnoreCase);

        private static PoolState StateOf(string source)
        {
            var name = string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim();
            lock (Pools)
            {
                PoolState state;
                if (Pools.TryGetValue(name, out state))
                {
                    return state;
                }

                state = new PoolState();
                Pools[name] = state;
                return state;
            }
        }

        /// <summary>把「一行一个 / 逗号 / 分号」混写的 key 串拆成去重数组，保留原始顺序。</summary>
        public static string[] ParseKeys(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new string[0];
            }

            var seen = new List<string>();
            foreach (var piece in raw.Split(new[] { '\r', '\n', ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var key = piece.Trim();
                if (key.Length == 0)
                {
                    continue;
                }

                if (!seen.Contains(key, StringComparer.Ordinal))
                {
                    seen.Add(key);
                }
            }

            return seen.ToArray();
        }

        /// <summary>实际参与的 key 列表：主 key 打头，启用账号池时再拼上备用 key。</summary>
        public static string[] Effective(bool enabled, string primary, string extras)
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(primary))
            {
                list.Add(primary.Trim());
            }

            if (enabled)
            {
                foreach (var key in ParseKeys(extras))
                {
                    if (!list.Contains(key, StringComparer.Ordinal))
                    {
                        list.Add(key);
                    }
                }
            }

            return list.ToArray();
        }

        /// <summary>
        /// 取下一把可用 key。未启用账号池 → 直接返回主 key（旧行为）。
        /// 全部处于冷却时返回最早解禁的那把，避免整轮任务停摆。
        /// </summary>
        public static string Next(string source, bool enabled, string primary, string extras)
        {
            if (!enabled)
            {
                var single = (primary ?? "").Trim();
                return single.Length == 0 ? null : single;
            }

            var keys = Effective(true, primary, extras);
            if (keys.Length == 0)
            {
                return null;
            }

            var state = StateOf(source);
            lock (state.Sync)
            {
                SyncKeys(state, keys);

                var now = DateTime.UtcNow.Ticks;
                for (var i = 0; i < keys.Length; i++)
                {
                    var idx = (state.Index + i) % keys.Length;
                    var ks = state.Keys[keys[idx]];
                    if (ks.CooldownUntilTicks <= now)
                    {
                        state.Index = (idx + 1) % keys.Length;
                        ks.Uses++;
                        return keys[idx];
                    }
                }

                var bestIdx = 0;
                var bestTicks = long.MaxValue;
                for (var i = 0; i < keys.Length; i++)
                {
                    var ks = state.Keys[keys[i]];
                    if (ks.CooldownUntilTicks < bestTicks)
                    {
                        bestTicks = ks.CooldownUntilTicks;
                        bestIdx = i;
                    }
                }

                state.Index = (bestIdx + 1) % keys.Length;
                state.Keys[keys[bestIdx]].Uses++;
                return keys[bestIdx];
            }
        }

        /// <summary>回填一次请求结果：401/403/429 让该 key 进冷却，其它状态不动冷却。</summary>
        public static void Report(string source, string key, int status, string note)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            var state = StateOf(source);
            lock (state.Sync)
            {
                var trimmed = key.Trim();
                KeyState ks;
                if (!state.Keys.TryGetValue(trimmed, out ks))
                {
                    ks = new KeyState();
                    state.Keys[trimmed] = ks;
                }

                ks.LastStatus = status;

                if (status == 401 || status == 403 || status == 429)
                {
                    ks.Failures++;
                    ks.LastError = string.IsNullOrWhiteSpace(note) ? "HTTP " + status : note;

                    var seconds = status == 401
                        ? CooldownUnauthorizedSeconds
                        : status == 403
                            ? CooldownForbiddenSeconds
                            : CooldownRateLimitedSeconds;

                    ks.CooldownUntilTicks = DateTime.UtcNow.AddSeconds(seconds).Ticks;
                    return;
                }

                if (status >= 200 && status < 300)
                {
                    ks.Failures = 0;
                    ks.LastError = "";
                    ks.CooldownUntilTicks = 0;
                }
            }
        }

        public static List<ApiKeyInfo> Snapshot(string source, bool enabled, string primary, string extras)
        {
            var keys = Effective(enabled, primary, extras);
            var state = StateOf(source);
            var list = new List<ApiKeyInfo>();

            lock (state.Sync)
            {
                SyncKeys(state, keys);
                var now = DateTime.UtcNow.Ticks;

                for (var i = 0; i < keys.Length; i++)
                {
                    var ks = state.Keys[keys[i]];
                    var left = ks.CooldownUntilTicks > now
                        ? (long)Math.Ceiling(TimeSpan.FromTicks(ks.CooldownUntilTicks - now).TotalSeconds)
                        : 0;

                    list.Add(new ApiKeyInfo
                    {
                        Index = i,
                        Primary = i == 0,
                        Masked = Mask(keys[i]),
                        Uses = ks.Uses,
                        Failures = ks.Failures,
                        LastStatus = ks.LastStatus,
                        CooldownRemainingSeconds = left,
                        State = left > 0 ? "cooldown" : (ks.Uses > 0 ? "ok" : "idle"),
                        LastError = ks.LastError ?? ""
                    });
                }
            }

            return list;
        }

        /// <summary>
        /// 演练：从当前指针开始，接下来 count 次会用哪几把 key（**只读，不改指针、不计数**）。
        /// 用于「测试」按钮里给人看轮询顺序是不是符合预期。
        /// </summary>
        public static string[] Peek(string source, bool enabled, string primary, string extras, int count)
        {
            if (count < 1)
            {
                return new string[0];
            }

            var keys = Effective(enabled, primary, extras);
            if (keys.Length == 0)
            {
                return new string[0];
            }

            var state = StateOf(source);
            lock (state.Sync)
            {
                SyncKeys(state, keys);

                var now = DateTime.UtcNow.Ticks;
                var available = new List<string>();
                for (var i = 0; i < keys.Length; i++)
                {
                    var key = keys[(state.Index + i) % keys.Length];
                    if (state.Keys[key].CooldownUntilTicks <= now)
                    {
                        available.Add(key);
                    }
                }

                if (available.Count == 0)
                {
                    return new string[0];
                }

                var result = new List<string>();
                for (var i = 0; i < count; i++)
                {
                    result.Add(available[i % available.Count]);
                }

                return result.ToArray();
            }
        }

        public static void Reset(string source)        {
            var state = StateOf(source);
            lock (state.Sync)
            {
                state.Index = 0;
                foreach (var ks in state.Keys.Values)
                {
                    ks.CooldownUntilTicks = 0;
                    ks.Failures = 0;
                    ks.LastError = "";
                }
            }
        }

        /// <summary>key 变了（增删改）就把轮询指针和旧状态重置，避免指针停在已删除的位上。</summary>
        private static void SyncKeys(PoolState state, string[] keys)
        {
            var signature = string.Join("\u0001", keys);
            if (string.Equals(state.Signature, signature, StringComparison.Ordinal))
            {
                return;
            }

            state.Signature = signature;
            state.Index = 0;

            var alive = new HashSet<string>(keys, StringComparer.Ordinal);
            foreach (var dead in state.Keys.Keys.Where(k => !alive.Contains(k)).ToList())
            {
                state.Keys.Remove(dead);
            }

            foreach (var key in keys)
            {
                if (!state.Keys.ContainsKey(key))
                {
                    state.Keys[key] = new KeyState();
                }
            }
        }

        /// <summary>日志/页面用：只露头尾 4 位，不留全量 key。</summary>
        public static string Mask(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return "";
            }

            var k = key.Trim();
            if (k.Length <= 8)
            {
                return new string('*', Math.Max(3, k.Length));
            }

            return k.Substring(0, 4) + "…" + k.Substring(k.Length - 4) + "（" + k.Length + " 位）";
        }
    }

    public sealed class ApiKeyInfo
    {
        public int Index { get; set; }
        public bool Primary { get; set; }
        public string Masked { get; set; }
        public long Uses { get; set; }
        public int Failures { get; set; }
        public int LastStatus { get; set; }
        public long CooldownRemainingSeconds { get; set; }
        /// <summary>idle（还没用过）/ ok / cooldown</summary>
        public string State { get; set; }
        public string LastError { get; set; }
    }
}
