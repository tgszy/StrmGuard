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
        /// 用途现在只剩两件：① 升级后一次性清掉旧版本写进去的默认触发器；
        /// ② 给「存储清理」找得到各任务上次运行时间（报表用）。
        /// 本插件<b>不再主动添加任何触发器</b>——要定时跑什么，请到 Emby 的「计划任务」里自己加。
        /// </summary>
        internal static ITaskManager TaskManager { get; set; }

        /// <summary>
        /// Emby 的日志器，同样由 StrmGuardService 注入（BasePlugin 没有 Logger 属性）。
        /// 只在启动期的清理动作里用到，没注入时静默跳过日志。
        /// </summary>
        internal static MediaBrowser.Model.Logging.ILogger Log { get; set; }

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
                // 抽屉入口走这个名字：Emby 对配置页 HTML 的响应带 Cache-Control: public，
                // 改了内容浏览器也可能继续用缓存里那份（实测硬刷都未必换掉），换 name 才能稳定拿到新页面。
                // 0.1.31 收口：以前每改一次就新增一个名字，堆了 6 个页面 + 8 个脚本名；
                // 现在只保留「当前名 + 上一发布版用过的名字」，其余全部删掉。
                new PluginPageInfo
                {
                    Name = "strmguardpage8",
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
                new PluginPageInfo
                {
                    // v0.1.31 发布版用的名字，留着给「升级前就开着页面、浏览器里缓存了旧 HTML」的场景兜底
                    Name = "strmguardpage3",
                    DisplayName = "STRM Guard",
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.html",
                    IsMainConfigPage = false,
                    EnableInMainMenu = false
                },
                // 页面脚本：HTML 里 data-controller="__plugin/strmguardpagejs9" 指向这里。
                // Emby 用「插件版本号」当 js 的 cache buster，不升版本号时同一个 URL 的内容变了
                // 浏览器也不会重新拉（实测普通刷新都吃到旧脚本），所以每次改脚本换一个名字。
                new PluginPageInfo
                {
                    Name = "strmguardpagejs10",
                    DisplayName = "STRM Guard",
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.js",
                    IsMainConfigPage = false
                },
                new PluginPageInfo
                {
                    // 同上：给缓存了 v0.1.31 那个旧 HTML 的浏览器兜底
                    Name = "strmguardpagejs5",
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
        /// 保存配置。只落盘，不再顺手改计划任务触发器 ——
        /// 0.1.31 之前这里会把「每日维护」的触发器按配置重写一遍，现在改成完全不碰。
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
        }

        /// <summary>
        /// 一次性清掉旧版本写进去的默认触发器（0.1.31 及以前每个任务都自带每日/每 N 小时触发器）。
        ///
        /// 只做一次，靠配置里的 <c>TaskTriggersPurgedV1</c> 标记；清完之后用户在 Emby「计划任务」页
        /// 自己加的触发器不会被本插件再动。清不干净（拿不到 TaskManager）时不打标记，下次启动再试。
        /// </summary>
        public void PurgeLegacyTaskTriggers()
        {
            try
            {
                var cfg = Configuration;
                if (cfg != null && cfg.TaskTriggersPurgedV1)
                {
                    return;
                }

                var manager = TaskManager;
                if (manager == null)
                {
                    return;
                }

                var workers = manager.ScheduledTasks;
                if (workers == null)
                {
                    // 任务还没注册完（IService 构造早于任务扫描），下次启动再来
                    return;
                }

                var cleared = 0;
                foreach (var worker in workers)
                {
                    if (worker == null)
                    {
                        continue;
                    }

                    var task = worker.ScheduledTask;
                    if (task == null)
                    {
                        continue;
                    }

                    // 只动本插件自己的任务，别碰 Emby 自带的和别的插件的
                    if (!string.Equals(task.Category, "STRM Guard", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var triggers = worker.Triggers;
                    if (triggers == null || triggers.Length == 0)
                    {
                        continue;
                    }

                    worker.Triggers = new TaskTriggerInfo[0];
                    worker.ReloadTriggerEvents();
                    cleared++;
                }

                if (cfg != null)
                {
                    cfg.TaskTriggersPurgedV1 = true;
                    base.UpdateConfiguration(cfg);
                }

                if (cleared > 0 && Log != null)
                {
                    Log.Info("STRM Guard: 已清空 {0} 个计划任务的默认触发器（以后只在 Emby 计划任务页手动配置）", cleared);
                }
            }
            catch (Exception ex)
            {
                // 清不掉不影响插件本身；没打标记，下次启动继续尝试
                try
                {
                    if (Log != null)
                    {
                        Log.Warn("STRM Guard: 清理默认触发器失败 - {0}", ex.Message);
                    }
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
