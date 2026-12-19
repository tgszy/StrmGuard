using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Logging;

namespace StrmGuard.Core
{
    /// <summary>插件数据目录的占用情况（体检页展示用，只读）。</summary>
    public sealed class StorageUsage
    {
        public string DataFolder { get; set; }

        /// <summary>数据目录总占用（MB）。</summary>
        public double TotalMb { get; set; }

        /// <summary>豆瓣缓存：占用、条目数、其中已过期的条目数。</summary>
        public double DoubanMb { get; set; }
        public int DoubanEntries { get; set; }
        public int DoubanExpired { get; set; }

        /// <summary>报告类文件（server-health-*.txt / multiversion-*.csv / *.log）：占用、个数、其中已过期个数。</summary>
        public double ReportMb { get; set; }
        public int ReportFiles { get; set; }
        public int ReportExpired { get; set; }

        /// <summary>状态库 state.xml 大小（MB）与条目数。</summary>
        public double StateMb { get; set; }

        /// <summary>残留的 *.tmp 个数。</summary>
        public int TmpFiles { get; set; }

        public int KeepDays { get; set; }
        public int MaxMb { get; set; }
        public int DoubanMaxEntries { get; set; }
    }

    public sealed class StorageCleanResult
    {
        public int DoubanRemoved { get; set; }
        public int ReportsRemoved { get; set; }
        public int TmpRemoved { get; set; }
        public double FreedMb { get; set; }
        public long ElapsedMs { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// 插件数据目录的家政：豆瓣缓存、报告文件、临时文件。
    ///
    /// 为什么需要它：<c>state.xml</c> 的条目数跟着媒体库走，是有界的；但下面三类是无界的，
    /// 挂机几个月就能把容器磁盘吃掉：
    ///   1) <c>douban/&lt;key&gt;/all.json</c> —— 刮过的每部片一个目录，过期了只「不命中」，从不删；
    ///   2) <c>server-health-yyyyMMdd.txt</c> / <c>multiversion-*.csv</c> —— 每次跑一份，永久累积；
    ///   3) <c>*.tmp</c> —— 写盘中途被打断留下的残骸（File.Replace 失败、容器被 kill）。
    ///
    /// 策略：过期先删 → 再按上限淘汰最旧的。所有阈值都能在配置里改，默认值偏保守，
    /// 删的永远是「本插件自己生成的中间产物」，不碰 state.xml、不碰媒体库里的旁车文件。
    /// </summary>
    public static class StorageJanitor
    {
        /// <summary>豆瓣命中缓存有效期，与 <see cref="StrmGuard.Scrape.DoubanCache"/> 里的 HitDays 保持一致。</summary>
        private const int DoubanHitDays = 30;

        /// <summary>豆瓣「查不到」占位有效期，与 DoubanCache 里的 MissDays 保持一致。</summary>
        private const int DoubanMissDays = 7;

        /// <summary>临时文件至少搁置这么久才视为残骸，正在写的不会被误删。</summary>
        private const int TmpMinAgeMinutes = 60;

        private static readonly string[] ReportPatterns = { "*.txt", "*.csv", "*.log", "*.tsv" };

        private static long Mb(long bytes)
        {
            return bytes / 1024L / 1024L;
        }

        private static double ToMb(long bytes)
        {
            return Math.Round(bytes / 1024.0 / 1024.0, 2);
        }

        public static long DirSize(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return 0;
            }

            long total = 0;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }

            return total;
        }

        /// <summary>报告文件清单（数据目录根目录下，报告类后缀）。</summary>
        private static List<FileInfo> ReportFiles(string folder)
        {
            var list = new List<FileInfo>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return list;
            }

            foreach (var pattern in ReportPatterns)
            {
                try
                {
                    foreach (var path in Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var info = new FileInfo(path);
                            // state.xml 不是报告，别混进来
                            if (string.Equals(info.Name, "state.xml", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            list.Add(info);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            return list;
        }

        /// <summary>豆瓣缓存条目目录（不含 <c>0_</c> 占位）。</summary>
        private static List<DirectoryInfo> DoubanEntries(string root)
        {
            var list = new List<DirectoryInfo>();
            if (!Directory.Exists(root))
            {
                return list;
            }

            try
            {
                foreach (var dir in new DirectoryInfo(root).GetDirectories())
                {
                    list.Add(dir);
                }
            }
            catch (Exception)
            {
            }

            return list;
        }

        private static bool IsMissingPlaceholder(DirectoryInfo dir)
        {
            return dir.Name.StartsWith("0_", StringComparison.Ordinal);
        }

        private static DateTime DoubanStamp(DirectoryInfo dir)
        {
            try
            {
                var json = Path.Combine(dir.FullName, "all.json");
                return File.Exists(json) ? File.GetLastWriteTimeUtc(json) : dir.LastWriteTimeUtc;
            }
            catch (Exception)
            {
                return dir.LastWriteTimeUtc;
            }
        }

        /// <summary>过期判定：命中缓存 30 天、占位 7 天。</summary>
        private static bool IsDoubanExpired(DirectoryInfo dir, DateTime utcNow)
        {
            var days = IsMissingPlaceholder(dir) ? DoubanMissDays : DoubanHitDays;
            return (utcNow - DoubanStamp(dir)).TotalDays > days;
        }

        /// <summary>只统计，不删任何东西。</summary>
        public static StorageUsage Inspect(string folder, PluginConfiguration cfg)
        {
            var usage = new StorageUsage
            {
                DataFolder = folder,
                KeepDays = cfg == null ? 30 : cfg.StorageReportKeepDays,
                MaxMb = cfg == null ? 200 : cfg.StorageMaxMb,
                DoubanMaxEntries = cfg == null ? 20000 : cfg.DoubanMaxEntries
            };

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return usage;
            }

            usage.TotalMb = ToMb(DirSize(folder));

            var statePath = Path.Combine(folder, "state.xml");
            try
            {
                if (File.Exists(statePath))
                {
                    usage.StateMb = ToMb(new FileInfo(statePath).Length);
                }
            }
            catch (Exception)
            {
            }

            var utcNow = DateTime.UtcNow;
            var root = Path.Combine(folder, "douban");
            var entries = DoubanEntries(root);
            usage.DoubanEntries = entries.Count;
            usage.DoubanMb = ToMb(DirSize(root));
            usage.DoubanExpired = entries.Count(d => IsDoubanExpired(d, utcNow));

            var reports = ReportFiles(folder);
            usage.ReportFiles = reports.Count;
            usage.ReportMb = ToMb(reports.Sum(r => r.Length));
            usage.ReportExpired = reports.Count(r => (utcNow - r.LastWriteTimeUtc).TotalDays > usage.KeepDays);

            try
            {
                usage.TmpFiles = Directory.EnumerateFiles(folder, "*.tmp", SearchOption.TopDirectoryOnly).Count();
            }
            catch (Exception)
            {
            }

            return usage;
        }

        /// <summary>
        /// 执行清理。三步顺序固定：先删过期 → 再删残骸 → 最后按上限淘汰最旧的。
        /// 任何一步失败都只记日志继续，不抛异常（这是后台家务，不能把调用它的任务搞挂）。
        /// </summary>
        public static StorageCleanResult Clean(string folder, PluginConfiguration cfg, ILogger logger)
        {
            var result = new StorageCleanResult();
            var watch = Stopwatch.StartNew();

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                result.Message = "数据目录不存在，跳过";
                result.ElapsedMs = watch.ElapsedMilliseconds;
                return result;
            }

            var keepDays = cfg == null ? 30 : cfg.StorageReportKeepDays;
            var maxMb = cfg == null ? 200 : cfg.StorageMaxMb;
            var doubanMax = cfg == null ? 20000 : cfg.DoubanMaxEntries;

            long before = DirSize(folder);
            var utcNow = DateTime.UtcNow;

            // 1) 豆瓣缓存：先删过期的
            var root = Path.Combine(folder, "douban");
            var entries = DoubanEntries(root);
            foreach (var dir in entries.Where(d => IsDoubanExpired(d, utcNow)))
            {
                if (TryDeleteDir(dir.FullName, logger))
                {
                    result.DoubanRemoved++;
                }
            }

            // 2) 豆瓣缓存：再按条数上限淘汰最久未访问的（占位优先淘汰，它最没用）
            if (doubanMax > 0)
            {
                var alive = DoubanEntries(root)
                    .OrderBy(d => IsMissingPlaceholder(d) ? 0 : 1)
                    .ThenBy(DoubanStamp)
                    .ToList();

                // 用下标推进，不在 foreach 里改集合（会抛 InvalidOperationException）
                int index = 0;
                while (alive.Count > doubanMax && index < alive.Count)
                {
                    var dir = alive[index];
                    if (TryDeleteDir(dir.FullName, logger))
                    {
                        result.DoubanRemoved++;
                        alive.RemoveAt(index);
                    }
                    else
                    {
                        index++;
                    }
                }
            }

            // 3) 报告文件：先删过期的
            var reports = ReportFiles(folder);
            foreach (var file in reports.Where(f => (utcNow - f.LastWriteTimeUtc).TotalDays > keepDays))
            {
                if (TryDeleteFile(file.FullName, logger))
                {
                    result.ReportsRemoved++;
                }
            }

            // 4) 报告文件：总占用超上限时，从最旧的删到不超
            if (maxMb > 0)
            {
                var alive = ReportFiles(folder).OrderBy(f => f.LastWriteTimeUtc).ToList();
                long reportBytes = alive.Sum(f => f.Length);
                long doubanBytes = DirSize(root);
                long stateBytes = 0;
                try
                {
                    var statePath = Path.Combine(folder, "state.xml");
                    if (File.Exists(statePath))
                    {
                        stateBytes = new FileInfo(statePath).Length;
                    }
                }
                catch (Exception)
                {
                }

                long limit = maxMb * 1024L * 1024L;
                foreach (var file in alive)
                {
                    if (reportBytes + doubanBytes + stateBytes <= limit)
                    {
                        break;
                    }

                    if (TryDeleteFile(file.FullName, logger))
                    {
                        reportBytes -= file.Length;
                        result.ReportsRemoved++;
                    }
                }
            }

            // 5) *.tmp 残骸
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.tmp", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((utcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes < TmpMinAgeMinutes)
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (TryDeleteFile(path, logger))
                    {
                        result.TmpRemoved++;
                    }
                }
            }
            catch (Exception)
            {
            }

            long after = DirSize(folder);
            result.FreedMb = ToMb(Math.Max(0, before - after));
            result.ElapsedMs = watch.ElapsedMilliseconds;
            result.Message = string.Format(
                "清理完成：豆瓣缓存 -{0} 项，报告 -{1} 个，临时文件 -{2} 个，释放 {3} MB（{4} ms）",
                result.DoubanRemoved, result.ReportsRemoved, result.TmpRemoved, result.FreedMb, result.ElapsedMs);

            if (logger != null)
            {
                if (result.DoubanRemoved + result.ReportsRemoved + result.TmpRemoved > 0)
                {
                    logger.Info("STRM Guard: " + result.Message);
                }
                else
                {
                    logger.Debug("STRM Guard: 存储清理无变化（当前占用 {0} MB，上限 {1} MB）", ToMb(after), maxMb);
                }
            }

            return result;
        }

        /// <summary>按配置决定要不要清（启动、每日维护、按钮三处共用）。</summary>
        public static StorageCleanResult CleanIfEnabled(string folder, PluginConfiguration cfg, ILogger logger)
        {
            if (cfg != null && !cfg.StorageCleanupEnabled)
            {
                return new StorageCleanResult { Message = "存储清理已关闭" };
            }

            return Clean(folder, cfg, logger);
        }

        private static bool TryDeleteDir(string path, ILogger logger)
        {
            try
            {
                Directory.Delete(path, true);
                return true;
            }
            catch (Exception ex)
            {
                if (logger != null)
                {
                    logger.Debug("STRM Guard: 删除目录失败 {0} - {1}", path, ex.Message);
                }

                return false;
            }
        }

        private static bool TryDeleteFile(string path, ILogger logger)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex)
            {
                if (logger != null)
                {
                    logger.Debug("STRM Guard: 删除文件失败 {0} - {1}", path, ex.Message);
                }

                return false;
            }
        }
    }
}
