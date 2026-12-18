using System;
using System.IO;
using System.Text;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;

namespace StrmGuard.Core
{
    /// <summary>
    /// 插件的运行时单例：闸门 + 状态库。任务与服务都通过它共享同一份熔断计数和状态，
    /// 这样"某个域名已经被风控"这件事，四个任务都能立刻知道。
    /// </summary>
    public sealed class StrmGuardRuntime
    {
        private static readonly StrmGuardRuntime Instance = new StrmGuardRuntime();

        private readonly object _sync = new object();
        private CloudDriveGovernor _governor;
        private StrmStateStore _state;
        private string _dataFolder;

        private ILogger _logger = new SilentLogger();

        public static StrmGuardRuntime Current
        {
            get { return Instance; }
        }

        private StrmGuardRuntime()
        {
            _governor = new CloudDriveGovernor(new SilentLogger());
            var fallback = Path.Combine(Path.GetTempPath(), "StrmGuard");
            _dataFolder = fallback;
            _state = new StrmStateStore(Path.Combine(fallback, "state.xml"), _logger);
        }

        public CloudDriveGovernor Governor
        {
            get { return _governor; }
        }

        public StrmStateStore State
        {
            get { return _state; }
        }

        public string DataFolder
        {
            get { return _dataFolder; }
        }

        /// <summary>
        /// 由任务/服务在入口处调用。第一次带真实 logger 与数据目录的调用会替换掉占位实现。
        /// </summary>
        public void Attach(ILogger logger, string dataFolderPath)
        {
            lock (_sync)
            {
                if (string.IsNullOrWhiteSpace(dataFolderPath))
                {
                    return;
                }

                var normalized = dataFolderPath.TrimEnd('/').TrimEnd('\\');
                if (string.Equals(normalized, _dataFolder, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                try
                {
                    if (!Directory.Exists(normalized))
                    {
                        Directory.CreateDirectory(normalized);
                    }
                }
                catch (Exception)
                {
                    return;
                }

                _dataFolder = normalized;
                _logger = logger ?? new SilentLogger();
                GuardRules.AttachLogger(_logger);
                _governor = new CloudDriveGovernor(_logger);
                _state = new StrmStateStore(Path.Combine(normalized, "state.xml"), _logger);
            }
        }

        private sealed class SilentLogger : ILogger
        {
            public void Info(string message, params object[] paramList)
            {
            }

            public void Error(string message, params object[] paramList)
            {
            }

            public void Warn(string message, params object[] paramList)
            {
            }

            public void Debug(string message, params object[] paramList)
            {
            }

            public void Fatal(string message, params object[] paramList)
            {
            }

            public void FatalException(string message, Exception exception, params object[] paramList)
            {
            }

            public void ErrorException(string message, Exception exception, params object[] paramList)
            {
            }

            public void LogMultiline(string message, LogSeverity severity, StringBuilder additionalContent)
            {
            }

            public void Log(LogSeverity severity, string message, params object[] paramList)
            {
            }

            public void Log(LogSeverity severity, ReadOnlyMemory<char> message)
            {
            }

            public void Error(ReadOnlyMemory<char> message)
            {
            }

            public void Warn(ReadOnlyMemory<char> message)
            {
            }

            public void Info(ReadOnlyMemory<char> message)
            {
            }

            public void Debug(ReadOnlyMemory<char> message)
            {
            }
        }
    }

    /// <summary>跨任务共用的规则判断。</summary>
    public static class GuardRules
    {
        /// <summary>连续读不到播放会话的次数（用于熔断，避免任务永久停摆）。</summary>
        private static int _playbackFailures;

        private static ILogger _logger;

        /// <summary>由 StrmGuardRuntime.Attach 注入，拿不到就用空实现（不影响判定）。</summary>
        internal static void AttachLogger(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>静默时段内定时任务直接跳过；手动通过 API 触发时同样生效（force 除外）。</summary>
        public static bool InQuietHours(PluginConfiguration cfg, DateTime localNow)
        {
            if (cfg == null || !cfg.QuietHoursEnabled)
            {
                return false;
            }

            var start = cfg.QuietHoursStartHour % 24;
            var end = cfg.QuietHoursEndHour % 24;
            var hour = localNow.Hour;

            if (start == end)
            {
                return false;
            }

            if (start < end)
            {
                return hour >= start && hour < end;
            }

            // 跨零点，例如 23 → 6
            return hour >= start || hour < end;
        }

        /// <summary>解析逗号/分号分隔的字符串配置。</summary>
        public static string[] Split(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new string[0];
            }

            var parts = raw.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new string[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                result[i] = parts[i].Trim();
            }

            return result;
        }

        /// <summary>
        /// 统一的「现在该不该跑」判断：总开关之外，还看静默时段和是否有人在看片。
        /// 有人正在播放时暂停后台任务，避免刮削/探测和播放抢网盘带宽——这是网盘库最容易忽略的一点。
        /// </summary>
        public static bool ShouldSkip(PluginConfiguration cfg, ISessionManager sessionManager, DateTime localNow, out string reason)
        {
            reason = null;

            if (cfg == null)
            {
                reason = "配置为空";
                return true;
            }

            if (cfg.QuietHoursEnabled && InQuietHours(cfg, localNow))
            {
                reason = "静默时段 " + cfg.QuietHoursStartHour + ":00-" + cfg.QuietHoursEndHour + ":00";
                return true;
            }

            if (cfg.PauseOnPlayback && HasActivePlayback(sessionManager))
            {
                reason = "有人正在播放，后台任务让路";
                return true;
            }

            return false;
        }

        /// <summary>
        /// 当前是否有活跃播放会话。
        /// 0.1.31：读取失败不再静默放行 —— 前 3 次按「有人在看」处理（宁可少跑一轮，
        /// 也不在有人看片时去打网盘），连续失败超过 3 次才放行并写日志，
        /// 避免 ISessionManager 长期异常导致后台任务永久停摆。
        /// </summary>
        private static void LogWarn(string message, params object[] args)
        {
            if (_logger != null)
            {
                _logger.Warn(message, args);
            }
        }

        private static bool HasActivePlayback(ISessionManager sessionManager)
        {
            if (sessionManager == null)
            {
                return false;
            }

            try
            {
                var sessions = sessionManager.Sessions;
                if (sessions == null)
                {
                    return false;
                }

                foreach (var session in sessions)
                {
                    if (session != null && session.NowPlayingItem != null)
                    {
                        _playbackFailures = 0;
                        return true;
                    }
                }

                _playbackFailures = 0;
            }
            catch (Exception ex)
            {
                _playbackFailures++;
                if (_playbackFailures <= 3)
                {
                    LogWarn("STRM Guard: 读取播放会话失败（第 {0} 次），本轮按「有人在看」处理，任务让路：{1}",
                        _playbackFailures, ex.Message);
                    return true;
                }

                LogWarn("STRM Guard: 连续 {0} 次读不到播放会话，放宽为放行以免任务永久停摆：{1}",
                    _playbackFailures, ex.Message);
                return false;
            }

            return false;
        }

        public static string ToLocalTime(long utcTicks)
        {
            if (utcTicks <= 0)
            {
                return "";
            }

            return new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
    }
}
