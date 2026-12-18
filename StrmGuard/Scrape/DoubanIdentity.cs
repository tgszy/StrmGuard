using System;
using System.Collections.Generic;
using System.Text;

namespace StrmGuard.Scrape
{
    /// <summary>一组「豆瓣访问身份」：UA + 可选 Cookie。</summary>
    public sealed class DoubanIdentity
    {
        public string UserAgent { get; set; }
        public string Cookie { get; set; }
        public string Label { get; set; }
    }

    /// <summary>
    /// 豆瓣身份池。
    ///
    /// 先把话说清楚：**豆瓣没有公开 API，也没有 API Key 这种东西**。
    /// 网上说的「豆瓣 API」早在 2019 年就关了，官方 Douban 插件走的也是网页/移动端接口。
    /// 所以这里做不出 TMDB 那种「多把 key 轮询扩配额」，能做的是同一件事的等效物：
    ///   轮流换「浏览器身份」（多组 UA + Cookie）去打接口，把「同 IP 同 UA 打十几个就 403」
    ///   变成「几个身份分摊」，撞到 403 就换下一个身份重试一次。
    ///
    /// 内置 3 个移动端 UA（rexxar 只认移动 UA）；用户填的 Cookie 会跟内置 UA 配对轮询。
    /// </summary>
    public static class DoubanIdentityPool
    {
        private static readonly string[] MobileUas =
        {
            "Mozilla/5.0 (iPhone; CPU iPhone OS 14_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/14.0 Mobile/15E148 Safari/604.1",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 16_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.6 Mobile/15E148 Safari/604.1",
            "Mozilla/5.0 (Linux; Android 12; Pixel 5) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Mobile Safari/537.36"
        };

        private static int _cursor;

        /// <summary>按配置生成身份列表。池没开 = 只有内置 UA、不带 Cookie（等价旧行为）。</summary>
        public static List<DoubanIdentity> Build(PluginConfiguration cfg)
        {
            var list = new List<DoubanIdentity>();

            var cookies = new List<string>();
            if (cfg != null && cfg.DoubanIdentityPoolEnabled && !string.IsNullOrWhiteSpace(cfg.DoubanCookies))
            {
                foreach (var line in cfg.DoubanCookies.Replace("\r", "").Split('\n'))
                {
                    var one = (line ?? "").Trim();
                    if (one.Length > 0 && !one.StartsWith("#", StringComparison.Ordinal))
                    {
                        cookies.Add(one);
                    }
                }
            }

            if (cookies.Count == 0)
            {
                foreach (var ua in MobileUas)
                {
                    list.Add(new DoubanIdentity { UserAgent = ua, Cookie = null, Label = "匿名" });
                }

                return list;
            }

            // 有 Cookie 时：每个 Cookie 配一个 UA，轮着用；用完再套内置 UA 兜底
            for (var i = 0; i < cookies.Count; i++)
            {
                list.Add(new DoubanIdentity
                {
                    UserAgent = MobileUas[i % MobileUas.Length],
                    Cookie = cookies[i],
                    Label = "账号 " + (i + 1)
                });
            }

            return list;
        }

        /// <summary>取下一个身份（进程内轮询，多线程安全靠 Interlocked）。</summary>
        public static DoubanIdentity Next(List<DoubanIdentity> pool)
        {
            if (pool == null || pool.Count == 0)
            {
                return new DoubanIdentity { UserAgent = MobileUas[0], Label = "匿名" };
            }

            var i = System.Threading.Interlocked.Increment(ref _cursor);
            var idx = Math.Abs(i % pool.Count);
            return pool[idx];
        }

        /// <summary>把 Cookie 里的人话错误挑出来（配置页保存时提示用）。</summary>
        public static string Validate(string cookies, out int valid)
        {
            valid = 0;
            if (string.IsNullOrWhiteSpace(cookies))
            {
                return "";
            }

            var bad = new StringBuilder();
            var index = 0;
            foreach (var line in cookies.Replace("\r", "").Split('\n'))
            {
                var one = (line ?? "").Trim();
                if (one.Length == 0 || one.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                index++;
                if (one.IndexOf('=') < 0)
                {
                    bad.Append("第 ").Append(index).Append(" 行不像 Cookie（应形如 bid=xxx; dbcl2=yyy）；");
                    continue;
                }

                valid++;
            }

            return bad.ToString();
        }
    }
}
