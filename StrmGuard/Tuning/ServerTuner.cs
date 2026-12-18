using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Configuration;

namespace StrmGuard.Tuning
{
    public class TuningItem
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public string Current { get; set; }
        public string Recommended { get; set; }
        public string Reason { get; set; }
        public bool SafeToApply { get; set; }

        /// <summary>生效方式：立即（SaveConfiguration 后马上生效）/ 重启（要重启服务端才落地）。</summary>
        public string ApplyMode { get; set; } = "立即";

        /// <summary>应用时写入的新值（字符串形式，便于统一处理）。</summary>
        public string ApplyValue { get; set; }
    }

    public class ServerHealth
    {
        public long LibraryDbBytes { get; set; }
        public long CacheBytes { get; set; }
        public long WorkingSetMb { get; set; }
        public long ManagedHeapMb { get; set; }
        public long TotalAvailableMb { get; set; }
        public int CpuCount { get; set; }
        public List<TuningItem> Items { get; set; }
        public List<string> Warnings { get; set; }

        public ServerHealth()
        {
            Items = new List<TuningItem>();
            Warnings = new List<string>();
        }
    }

    /// <summary>
    /// Emby 服务端体检：读 system.xml 对应的 ServerConfiguration，算出「连接数 / 数据库缓存 / 内存」的建议值。
    /// 关键设计：**绝不直接改 system.xml**——Emby 关闭时会把内存里的配置写回文件，运行中手改会被静默覆盖。
    /// 一律走 IServerConfigurationManager.Configuration + SaveConfiguration()，由 Emby 自己落盘。
    /// </summary>
    public sealed class ServerTuner
    {
        private readonly IServerConfigurationManager _configManager;
        private readonly IApplicationPaths _paths;

        public ServerTuner(IServerConfigurationManager configManager, IApplicationPaths paths)
        {
            _configManager = configManager;
            _paths = paths;
        }

        public ServerConfiguration Config
        {
            get { return _configManager == null ? null : _configManager.Configuration; }
        }

        public ServerHealth Inspect()
        {
            var health = new ServerHealth
            {
                CpuCount = Environment.ProcessorCount,
                LibraryDbBytes = SizeOf(Path.Combine(_paths == null ? "" : _paths.DataPath, "library.db")),
                CacheBytes = DirSize(_paths == null ? null : _paths.CachePath),
                ManagedHeapMb = GC.GetTotalMemory(false) / 1024 / 1024,
                WorkingSetMb = CurrentWorkingSetMb()
            };

            health.TotalAvailableMb = ReadTotalAvailableMb();

            var cfg = Config;
            if (cfg == null)
            {
                health.Warnings.Add("读不到 ServerConfiguration，可能是不受支持的 Emby 版本");
                return health;
            }

            var dbMb = health.LibraryDbBytes / 1024 / 1024;
            var ramMb = health.TotalAvailableMb > 0 ? health.TotalAvailableMb : 2048;

            // ── 1. 库数据库连接数：4.9 起是多连接池，每条连接各自一份 cache
            var recommendedConnections = health.CpuCount >= 8 ? 5 : health.CpuCount >= 4 ? 4 : 3;
            health.Items.Add(Item(ServerConfigCompat.LibraryConnectionsKey, "库数据库连接数",
                ServerConfigCompat.GetLibraryConnections(cfg), recommendedConnections,
                "4.9 起每条连接各占一份 SQLite cache；在 " + health.CpuCount + " 核机器上 " + recommendedConnections +
                " 够用，调大会成倍吃内存（论坛实测 20 会使内存翻数倍）", true));

            // ── 2. 数据库缓存：约为 library.db 的 1.5 倍，但受内存与连接数双重约束
            var wantCache = (int)Math.Max(96, Math.Min(dbMb * 1.5, Math.Min(ramMb / 6.0, 1024)));
            if (recommendedConnections > 1)
            {
                wantCache = Math.Min(wantCache, 512);
            }

            health.Items.Add(Item("DatabaseCacheSizeMB", "数据库缓存 (MB)",
                cfg.DatabaseCacheSizeMB, wantCache,
                "library.db 约 " + dbMb + " MB，按 1.5 倍取 " + wantCache + " MB；再乘连接数 " +
                recommendedConnections + " 才是真实内存占用", true));

            // ── 3. 自动统计：大库建议关闭，避免关机时长时间 ANALYZE
            var analysis = dbMb > 500 ? 0 : 5000;
            health.Items.Add(Item("DatabaseAnalysisLimit", "数据库自动统计上限",
                cfg.DatabaseAnalysisLimit, analysis,
                dbMb > 500
                    ? "库已超过 500MB，自动 ANALYZE 会在关机时拖很久；设为 0 关闭，需要时手动 ANALYZE"
                    : "小库保持默认 5000 即可", false));

            // ── 4. 关机优化：大库建议关，避免关机超时
            health.Items.Add(Item("OptimizeDatabaseOnShutdown", "关机时优化数据库",
                cfg.OptimizeDatabaseOnShutdown ? 1 : 0, dbMb > 500 ? 0 : 1,
                dbMb > 500
                    ? "库较大，关机时全量整理容易超时甚至被强杀；改为用「启动时整理」定期跑"
                    : "小库可以保持开启", false));

            // ── 5. 启动时整理：一次性动作，跑完 Emby 自动改回 false
            health.Items.Add(new TuningItem
            {
                Key = "VacuumDatabaseOnStartup",
                Label = "下次启动执行 VACUUM/ANALYZE/REINDEX",
                Current = cfg.VacuumDatabaseOnStartup ? "true" : "false",
                Recommended = "true（一次性）",
                Reason = "库变大后这是唯一安全的整理姿势：停机由 Emby 自己做，跑完自动回 false；" +
                         "当前库 " + dbMb + " MB，碎片多时体积能缩 10%~30%",
                SafeToApply = false,
                ApplyMode = "重启",
                ApplyValue = "1"
            });

            // ── 6. 同时播放上限（"连接数"的另一半含义）
            health.Items.Add(Item("SimultaneousStreamLimit", "同时播放数上限",
                cfg.SimultaneousStreamLimit, cfg.SimultaneousStreamLimit,
                "0 = 不限制。要按上行带宽卡：人数 ≈ 上行 Mbps / 单路码率 Mbps（4K 直连按 60~80 Mbps 估）", false));

            // ── 7. 库监视去抖：这一项有两个作用，一是不让批量同步触发几十次扫描，二是决定「入库可见延迟」
            var monitorDelay = cfg.LibraryMonitorDelaySeconds;
            var wantDelay = monitorDelay > 60 || monitorDelay <= 0 ? 30 : monitorDelay;
            health.Items.Add(Item("LibraryMonitorDelaySeconds", "库监视去抖 (秒)",
                monitorDelay, wantDelay,
                "上报文件变更后，Emby 要等这个时间去抖完才真正建条目；" +
                "实测 4.10 默认 90 秒、4.9 常见 300 秒，改成 30 秒后 strm 入库基本「点上就出来」；" +
                "别设 0 或 3~5 秒，批量同步时会连触发几十次扫描把库锁死", true));

            // ── 8. 图片抽取超时
            health.Items.Add(Item("ImageExtractionTimeoutMs", "缩略图抽取超时 (ms)",
                cfg.ImageExtractionTimeoutMs, cfg.ImageExtractionTimeoutMs,
                "网盘直链场景下抽取很慢，保持默认 0（不限制）或 10000，别因为超时反复重试", false));

            // ── 体检结论
            if (health.WorkingSetMb > ramMb * 0.75 && ramMb > 0)
            {
                health.Warnings.Add("进程占用 " + health.WorkingSetMb + " MB，已超过可用内存的 75%，先降并发再考虑加内存");
            }

            if (ServerConfigCompat.GetLibraryConnections(cfg) >= 10)
            {
                health.Warnings.Add(ServerConfigCompat.LibraryConnectionsKey + "=" + ServerConfigCompat.GetLibraryConnections(cfg) +
                                    " 偏大，4.9 / 4.10 上这都是常见的「内存被吃光」原因之一");
            }

            if (health.CacheBytes > 20L * 1024 * 1024 * 1024)
            {
                health.Warnings.Add("cache 目录 " + (health.CacheBytes / 1024 / 1024 / 1024) + " GB，检查是否有大量预览图/转码残留");
            }

            if (monitorDelay > 60)
            {
                health.Warnings.Add("库监视去抖 " + monitorDelay + " 秒：strm 同步进来后要等这么久才会出现在库里，" +
                                    "想「同步完立刻能看」可以改成 30 秒");
            }

            return health;
        }

        private static TuningItem Item(string key, string label, int current, int recommended, string reason, bool safe)
        {
            return new TuningItem
            {
                Key = key,
                Label = label,
                Current = current.ToString(),
                Recommended = recommended.ToString(),
                Reason = reason + (current == recommended ? "（当前值已是建议值）" : ""),
                SafeToApply = safe && current != recommended,
                ApplyValue = recommended.ToString()
            };
        }

        /// <summary>把「安全项」的建议值写进 Emby 配置并落盘。返回改动项名称列表。</summary>
        public List<string> ApplySafe(ServerHealth health)
        {
            var applied = new List<string>();
            var cfg = Config;
            if (cfg == null || health == null)
            {
                return applied;
            }

            foreach (var item in health.Items.Where(i => i.SafeToApply))
            {
                int value;
                if (!int.TryParse(item.ApplyValue, out value))
                {
                    continue;
                }

                switch (item.Key)
                {
                    case "MaxLibraryDbConnections":
                    case "MaxLibraryDatabaseConnections":
                        ServerConfigCompat.SetLibraryConnections(cfg, value);
                        break;
                    case "DatabaseCacheSizeMB":
                        cfg.DatabaseCacheSizeMB = value;
                        break;
                    case "DatabaseAnalysisLimit":
                        cfg.DatabaseAnalysisLimit = value;
                        break;
                    case "OptimizeDatabaseOnShutdown":
                        cfg.OptimizeDatabaseOnShutdown = value != 0;
                        break;
                    case "SimultaneousStreamLimit":
                        cfg.SimultaneousStreamLimit = value;
                        break;
                    case "LibraryMonitorDelaySeconds":
                        cfg.LibraryMonitorDelaySeconds = value;
                        break;
                    case "ImageExtractionTimeoutMs":
                        cfg.ImageExtractionTimeoutMs = value;
                        break;
                    case "VacuumDatabaseOnStartup":
                        cfg.VacuumDatabaseOnStartup = value != 0;
                        break;
                    default:
                        continue;
                }

                applied.Add(item.Key + "=" + item.ApplyValue);
            }

            if (applied.Count > 0)
            {
                _configManager.SaveConfiguration();
            }

            return applied;
        }

        /// <summary>把 VacuumDatabaseOnStartup 置为 true，下次重启 Emby 自己整理数据库。</summary>
        public bool ScheduleVacuumOnNextStart()
        {
            var cfg = Config;
            if (cfg == null)
            {
                return false;
            }

            cfg.VacuumDatabaseOnStartup = true;
            _configManager.SaveConfiguration();
            return true;
        }

        /// <summary>强制一次完整 GC（含 LOH 压缩），返回前后工作集 MB。</summary>
        public long[] CollectGarbage()
        {
            var before = CurrentWorkingSetMb();
            GC.Collect(2, GCCollectionMode.Forced, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true);
            var after = CurrentWorkingSetMb();
            return new[] { before, after };
        }

        /// <summary>
        /// netstandard2.0 里没有 GC.GetGCMemoryInfo()，用反射在 .NET 6/8 运行时（Emby 4.9 自带）
        /// 取容器/系统可用内存；拿不到就返回 0，调用方按「未知」处理。
        /// </summary>
        private static long ReadTotalAvailableMb()
        {
            try
            {
                var method = typeof(GC).GetMethod("GetGCMemoryInfo", Type.EmptyTypes);
                if (method == null)
                {
                    return 0;
                }

                var info = method.Invoke(null, null);
                if (info == null)
                {
                    return 0;
                }

                var prop = info.GetType().GetProperty("TotalAvailableMemoryBytes");
                if (prop == null)
                {
                    return 0;
                }

                var bytes = prop.GetValue(info, null);
                return bytes == null ? 0 : Convert.ToInt64(bytes) / 1024 / 1024;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static long CurrentWorkingSetMb()
        {
            try
            {
                using (var process = Process.GetCurrentProcess())
                {
                    return process.WorkingSet64 / 1024 / 1024;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static long SizeOf(string path)
        {
            try
            {
                return string.IsNullOrEmpty(path) || !File.Exists(path) ? 0 : new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static long DirSize(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                {
                    return 0;
                }

                return Directory.GetFiles(path, "*", SearchOption.AllDirectories)
                    .Select(f =>
                    {
                        try { return new FileInfo(f).Length; }
                        catch (Exception) { return 0L; }
                    })
                    .Sum();
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
