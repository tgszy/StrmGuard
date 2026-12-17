using System;
using System.Collections.Generic;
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

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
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
                    EmbeddedResourcePath = ns + ".Configuration.configurationpage.html",
                    IsMainConfigPage = true,
                    EnableInMainMenu = false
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
