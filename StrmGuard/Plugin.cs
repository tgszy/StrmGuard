using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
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

        private readonly Guid _id = new Guid("9f2c1d5a-6b34-4c8e-9a11-7d3f0c2b6a41");

        /// <summary>
        /// 状态库（state.xml）、多版本报告、服务端体检记录都落在这里。
        /// 不能依赖 BasePlugin.DataFolderPath：它在部分发行版里为空，
        /// 插件会退回到容器 /tmp，重启即丢（0.1.6 修复）。
        /// </summary>
        private readonly string _dataFolder;

        public new string DataFolderPath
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
                    // 和管理台里的「神医助手」一样进左侧边栏，不然只能从「插件」列表里点进去
                    EnableInMainMenu = true,
                    MenuSection = "advanced",
                    MenuIcon = "video_settings"
                },
                // 页面脚本：HTML 里 data-controller="__plugin/strmguardpagejs" 指向这里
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
                var p = Instance;
                return p == null ? new PluginConfiguration() : p.Configuration ?? new PluginConfiguration();
            }
        }
    }
}
