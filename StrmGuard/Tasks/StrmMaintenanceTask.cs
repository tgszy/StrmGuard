using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Tuning;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 每日维护：读 Emby 的 ServerConfiguration 做体检（连接数 / 数据库缓存 / 内存），
    /// 顺手强制一次完整 GC。只报告、不擅自改配置——改配置要人在 REST 上点一次。
    /// </summary>
    public class StrmMaintenanceTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly IServerConfigurationManager _configManager;
        private readonly IApplicationPaths _appPaths;

        public StrmMaintenanceTask(
            ILogger logger,
            IServerConfigurationManager configManager,
            IApplicationPaths appPaths)
        {
            _logger = logger;
            _configManager = configManager;
            _appPaths = appPaths;
        }

        public string Name
        {
            get { return "STRM 服务端优化与内存回收"; }
        }

        public string Key
        {
            get { return "StrmGuardMaintenance"; }
        }

        public string Description
        {
            get { return "体检 Emby 连接数/数据库缓存配置、库与缓存体积、进程内存，做一次完整 GC 并出报告（不改配置）。"; }
        }

        public string Category
        {
            get { return "STRM Guard"; }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // 0.1.31：故意不给默认触发器。插件注册的 8 个任务全部改成「手动触发」，
            // 需要定时跑请到 Emby → 计划任务 → 「STRM Guard」分类下自己加触发器。
            // 插件自己不写触发器，就不会在升级后偷偷跑起来占带宽。
            return new TaskTriggerInfo[0];
        }

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            if (!cfg.EnableMaintenance)
            {
                _logger.Info("STRM Guard: 每日维护已关闭，跳过");
                return Task.CompletedTask;
            }

            var tuner = new ServerTuner(_configManager, _appPaths);
            var health = tuner.Inspect();

            var report = new StringBuilder();
            report.AppendLine("STRM Guard 服务端体检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            report.AppendLine("CPU: " + health.CpuCount + " 核  可用内存: " + health.TotalAvailableMb + " MB  进程工作集: " + health.WorkingSetMb + " MB  托管堆: " + health.ManagedHeapMb + " MB");
            report.AppendLine("library.db: " + (health.LibraryDbBytes / 1024 / 1024) + " MB  cache: " + (health.CacheBytes / 1024 / 1024) + " MB");
            report.AppendLine();

            foreach (var item in health.Items)
            {
                report.AppendLine(string.Format("[{0}] {1}: 当前 {2} → 建议 {3}  {4}",
                    item.ApplyMode == "重启" ? "重启生效" : "立即生效", item.Label, item.Current, item.Recommended, item.Reason));
            }

            foreach (var warning in health.Warnings)
            {
                report.AppendLine("⚠ " + warning);
            }

            var gc = tuner.CollectGarbage();
            report.AppendLine();
            report.AppendLine("GC: " + gc[0] + " MB -> " + gc[1] + " MB");

            _logger.Info("STRM Guard: 体检完成，工作集 {0} MB -> {1} MB，library.db {2} MB",
                gc[0], gc[1], health.LibraryDbBytes / 1024 / 1024);

            // 先做存储家政（清过期的豆瓣缓存、超期的报告、*.tmp 残骸），再写这次的报告，
            // 这样报告里能带上清理结果，也不会刚写完就被自己的清理规则扫到。
            // 默认开着（StorageCleanupEnabled），阈值在「服务端优化 → 存储与缓存清理」里改。
            try
            {
                var cleaned = StrmGuard.Core.StorageJanitor.CleanIfEnabled(runtime.DataFolder, cfg, _logger);
                report.AppendLine();
                report.AppendLine("存储清理: " + cleaned.Message);
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 存储清理失败 - {0}", ex.Message);
            }

            try
            {
                if (!string.IsNullOrEmpty(runtime.DataFolder) && Directory.Exists(runtime.DataFolder))
                {
                    var path = Path.Combine(runtime.DataFolder, "server-health-" + DateTime.Now.ToString("yyyyMMdd") + ".txt");
                    File.WriteAllText(path, report.ToString(), new UTF8Encoding(true));
                    _logger.Info("STRM Guard: 体检报告已写 {0}", path);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 写体检报告失败 - {0}", ex.Message);
            }

            progress.Report(100);
            return Task.CompletedTask;
        }
    }
}
