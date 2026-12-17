using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace StrmGuard.Proxy
{
    /// <summary>
    /// 局域网代理的签名 URL。
    ///
    /// 设计要点（为什么不直接把 strm 里的地址交给客户端）：
    ///   1) 隐藏直链：客户端 / 播放器只看到 Emby 的地址，网盘真实地址不会出现在播放记录、日志、分享里；
    ///   2) 每次播放都重新读一次 strm：网盘工具（如 CloudDrive2 / AList）刷新过直链后立刻生效，不用重扫库；
    ///   3) 有闸门：代理命中会记到 state 里，便于按域名观察真实播放请求量；
    ///   4) 只对「库里真实存在的 strm 路径」发链接，签名绑定路径 + 过期时间，
    ///      **不能用来代理任意 URL**（不是一个开放代理）。
    ///
    /// 网关本身只做 302，不搬流量：客户端仍然直连网盘。要真正中转，前置 Nginx/Caddy 反代
    /// （配置见 docs/v0.3-局域网代理与多源刮削.md）。
    /// </summary>
    public static class ProxyLink
    {
        /// <summary>签名长度（hex）。32 个字符足够抗暴力，同时把 URL 控制得短一点。</summary>
        private const int SignatureLength = 32;

        /// <summary>
        /// 最近一次从请求里看到的本机地址（形如 http://192.168.1.10:8096）。
        /// 配置里没填 ProxyBaseUrl 时用它兜底——前提是至少有一次带正确 Host 的请求进来过。
        /// </summary>
        public static string LastKnownBaseUrl { get; set; }

        /// <summary>解析代理地址前缀：配置优先，其次最近一次请求里看到的地址。</summary>
        public static string ResolveBaseUrl(PluginConfiguration cfg)
        {
            if (cfg != null && !string.IsNullOrWhiteSpace(cfg.ProxyBaseUrl))
            {
                return cfg.ProxyBaseUrl.Trim().TrimEnd('/');
            }

            return string.IsNullOrWhiteSpace(LastKnownBaseUrl) ? null : LastKnownBaseUrl.TrimEnd('/');
        }

        /// <summary>
        /// 保证配置里有密钥。第一次调用时生成 32 字节随机 hex 并落盘，
        /// 这样重启、升级都不会让已发出的链接立刻失效。
        /// </summary>
        public static string EnsureSecret(PluginConfiguration cfg)
        {
            if (cfg == null)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(cfg.ProxySecret) && cfg.ProxySecret.Length >= 32)
            {
                return cfg.ProxySecret;
            }

            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            cfg.ProxySecret = builder.ToString();

            var plugin = Plugin.Instance;
            if (plugin != null)
            {
                plugin.SaveConfiguration();
            }

            return cfg.ProxySecret;
        }

        public static long ExpiryTicks(int ttlMinutes)
        {
            var minutes = ttlMinutes < 1 ? 720 : ttlMinutes;
            return DateTime.UtcNow.AddMinutes(minutes).Ticks;
        }

        /// <summary>签名 = HMAC-SHA256(secret, path + "|" + expTicks) 的前 32 个 hex 字符。</summary>
        public static string Sign(string path, long expTicks, string secret)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(secret))
            {
                return string.Empty;
            }

            var payload = path + "|" + expTicks.ToString(CultureInfo.InvariantCulture);
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)))
            {
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString(0, SignatureLength);
            }
        }

        /// <summary>生成给客户端用的局域网代理地址。</summary>
        public static string BuildUrl(string baseUrl, string path, string secret, int ttlMinutes)
        {
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(secret))
            {
                return null;
            }

            var exp = ExpiryTicks(ttlMinutes);
            var sig = Sign(path, exp, secret);
            if (string.IsNullOrEmpty(sig))
            {
                return null;
            }

            return baseUrl.TrimEnd('/') + "/StrmGuard/Proxy" +
                   "?p=" + Base64UrlEncode(path) +
                   "&e=" + exp.ToString(CultureInfo.InvariantCulture) +
                   "&k=" + sig;
        }

        /// <summary>
        /// 校验签名。返回 false 时 error 里是给日志看的原因（过期 / 签名不符 / 参数缺失），
        /// 对外一律回 403，不区分原因，避免探测。
        /// </summary>
        public static bool Verify(string encodedPath, string expRaw, string signature, string secret, out string path, out string error)
        {
            path = null;
            error = null;

            if (string.IsNullOrWhiteSpace(encodedPath) || string.IsNullOrWhiteSpace(expRaw) || string.IsNullOrWhiteSpace(signature))
            {
                error = "参数缺失";
                return false;
            }

            if (string.IsNullOrEmpty(secret))
            {
                error = "插件未初始化密钥";
                return false;
            }

            long exp;
            if (!long.TryParse(expRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out exp))
            {
                error = "过期时间格式错误";
                return false;
            }

            if (exp <= DateTime.UtcNow.Ticks)
            {
                error = "链接已过期";
                return false;
            }

            string decoded;
            try
            {
                decoded = Base64UrlDecode(encodedPath);
            }
            catch (Exception)
            {
                error = "路径解码失败";
                return false;
            }

            var expected = Sign(decoded, exp, secret);
            if (!FixedTimeEquals(expected, signature))
            {
                error = "签名不符";
                return false;
            }

            path = decoded;
            return true;
        }

        /// <summary>定长比较，避免按字符提前返回泄露签名前缀。</summary>
        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            var diff = 0;
            for (var i = 0; i < a.Length; i++)
            {
                diff |= char.ToLowerInvariant(a[i]) ^ char.ToLowerInvariant(b[i]);
            }

            return diff == 0;
        }

        public static string Base64UrlEncode(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static string Base64UrlDecode(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var padded = value.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2:
                    padded += "==";
                    break;
                case 3:
                    padded += "=";
                    break;
            }

            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
    }
}
