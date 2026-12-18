using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Model.Serialization;

namespace StrmGuard
{
    /// <summary>
    /// 插件入口。Emby 通过构造函数注入 IApplicationPaths / IXmlSerializer，
    /// 配置序列化到 plugins/configurations/StrmGuard.xml。
    /// </summary>
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public static Plugin Instance { get; private set; }

        /// <summary>
        /// Emby 的计划任务管理器，由 StrmGuardService 在启动时注入（插件构造函数拿不到它）。
        /// 用途只有一个：保存配置后把「每日维护时间」同步到计划任务触发器上。
        /// </summary>
        internal static ITaskManager TaskManager { get; set; }

        /// <summary>
        /// Configuration 为空时的只读兜底。0.1.31 之前这里是每次 new 一个，
        /// 谁拿到它就写进去什么都不会保存（写的是临时对象），排查起来极费劲。
        /// </summary>
        private static readonly PluginConfiguration Fallback = new PluginConfiguration();

        private readonly Guid _id = new Guid("9f2c1d5a-6b34-4c8e-9a11-7d3f0c2b6a41");

        /// <summary>
        /// 状态库（state.xml）、多版本报告、服务端体检记录都落在这里。
        /// 不能依赖 BasePlugin.DataFolderPath：它在部分发行版里为空，
        /// 插件会退回到容器 /tmp，重启即丢（0.1.6 修复）。
        /// </summary>
        private readonly string _dataFolder;

        /// <summary>
        /// 插件自己的数据目录。0.1.31 改名：以前用 <c>new</c> 掩盖了 BasePlugin.DataFolderPath，
        /// 同一个名字在插件内和 Emby 内部指向不同目录，语义容易混。
        /// </summary>
        public string PluginDataFolder
        {
            get { return _dataFolder; }
        }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;

            try
            {
                var dir = Path.Combine(applicationPaths.DataPath, "StrmGuard");
                Directory.CreateDirectory(dir);
                _dataFolder = dir;
            }
            catch (Exception)
            {
                _dataFolder = null;
            }
        }

        public override string Name
        {
            get { return "STRM Guard"; }
        }

        public override string Description
        {
            get { return "STRM 资源治理：网盘限速熔断、增量入库、媒体信息探测、中文刮削与字幕落地。"; }
        }

        public override Guid Id
        {
            get { return _id; }
        }

        public IEnumerable<PluginPageInfo> GetPages()
        {
            var ns = GetType().Namespace;
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "configurationpage",
                    DisplayName = "STRM Guard",
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.html",
                    IsMainConfigPage = true,
                    // 进左侧边栏主菜单，否则只能从「插件」列表里点进去。
                    // 这里刻意不设 MenuSection：Emby 的前端只把「没有分组」的插件页收进
                    // 最后一轮无 section 的收集里，于是落到「高级」组（Plugins / API 密钥之后）。
                    // 写死 "advanced" 在 4.9 上不显示（4.9 的前端没有这个分组名，会被整体跳过），
                    // 写 "server" 又会跑到「Emby Server」组，位置和 4.10 不一致。
                    EnableInMainMenu = true,
                    MenuIcon = "video_settings"
                },
                // 页面脚本：HTML 里 data-controller="__plugin/strmguardpagejs2" 指向这里。
                // 两个名字都注册是为了兼容：Emby 用「插件版本号」当 js 的 cache buster，0.1.30 定版不升版本号，
                // 老浏览器里缓存的旧 HTML 仍在请求 strmguardpagejs，只留新名会 404 白屏；新 HTML 则走 js2 取新脚本。
                new PluginPageInfo
                {
                    Name = "strmguardpagejs2",
                    DisplayName = "STRM Guard",
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.js",
                    IsMainConfigPage = false
                },
                new PluginPageInfo
                {
                    Name = "strmguardpagejs",
                    DisplayName = "STRM Guard",
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.js",
                    IsMainConfigPage = false
                }
            };
        }

        /// <summary>
        /// 便捷读取配置（永远不会返回 null）。
        /// </summary>
        public static PluginConfiguration Settings
        {
            get
            {
                // 0.1.31：以前是每次 new 一个默认配置返回，谁写到返回值里都会静默丢弃。
                // 现在固定返回同一个兜底实例，并且把「配置还没加载好」这种瞬间异常也吃掉，
                // 不能让插件自己的配置读取把 Emby 的接口打成 400。
                try
                {
                    var p = Instance;
                    var cfg = p == null ? null : p.Configuration;
                    return cfg ?? Fallback;
                }
                catch (Exception)
                {
                    return Fallback;
                }
            }
        }

        /// <summary>
        /// 保存配置后把「每日维护时间」写进 Emby 计划任务的触发器。
        /// 页面上的「应用」按钮走的就是这条链路：保存配置 → 这里重写触发器。
        /// </summary>
        public override void UpdateConfiguration(BasePluginConfiguration configuration)
        {
            // 页面输入框、接口 POST、手改配置文件都可能塞进越界值，统一在落盘前收一次边界
            var cfg = configuration as PluginConfiguration;
            if (cfg != null)
            {
                cfg.Sanitize();
            }

            base.UpdateConfiguration(configuration);
            ApplyMaintenanceHour();
        }

        /// <summary>
        /// 按配置里的 MaintenanceHour 重写「每日维护」任务的每日触发器。
        /// 拿不到计划任务管理器时静默跳过（不影响配置本身已经保存）。
        /// </summary>
        public void ApplyMaintenanceHour()
        {
            try
            {
                var manager = TaskManager;
                if (manager == null)
                {
                    return;
                }

                var workers = manager.ScheduledTasks;
                if (workers == null)
                {
                    return;
                }

                var hour = 4;
                try
                {
                    var cfg = Configuration;
                    if (cfg != null)
                    {
                        hour = cfg.MaintenanceHour;
                    }
                }
                catch (Exception)
                {
                }

                if (hour < 0 || hour > 23)
                {
                    hour = 4;
                }

                foreach (var worker in workers)
                {
                    if (worker == null || !(worker.ScheduledTask is StrmGuard.Tasks.StrmMaintenanceTask))
                    {
                        continue;
                    }

                    worker.Triggers = new[]
                    {
                        new TaskTriggerInfo
                        {
                            Type = TaskTriggerInfo.TriggerDaily,
                            TimeOfDayTicks = TimeSpan.FromHours(hour).Ticks
                        }
                    };
                    worker.ReloadTriggerEvents();
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
