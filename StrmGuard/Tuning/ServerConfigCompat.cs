using System;
using System.Reflection;
using MediaBrowser.Model.Configuration;

namespace StrmGuard.Tuning
{
    /// <summary>
    /// 服务端配置的跨版本兼容层。
    /// Emby 4.10 把 <c>MaxLibraryDbConnections</c> 改名为 <c>MaxLibraryDatabaseConnections</c>，
    /// 并新增 <c>MaxAuthDbConnections</c> / <c>MaxOtherDbConnections</c>。
    /// 这里用反射按名字取，4.9 / 4.10 同一份代码都能跑，不用条件编译。
    /// </summary>
    internal static class ServerConfigCompat
    {
        private static readonly PropertyInfo LibraryConnections =
            typeof(ServerConfiguration).GetProperty("MaxLibraryDatabaseConnections") ??
            typeof(ServerConfiguration).GetProperty("MaxLibraryDbConnections");

        /// <summary>4.10 起为 MaxLibraryDatabaseConnections，4.9 为 MaxLibraryDbConnections。</summary>
        public static string LibraryConnectionsKey
        {
            get { return LibraryConnections == null ? "MaxLibraryDbConnections" : LibraryConnections.Name; }
        }

        public static bool SupportsLibraryConnections
        {
            get { return LibraryConnections != null && LibraryConnections.CanRead; }
        }

        public static int GetLibraryConnections(ServerConfiguration cfg)
        {
            if (cfg == null || LibraryConnections == null || !LibraryConnections.CanRead)
            {
                return 0;
            }

            try
            {
                var value = LibraryConnections.GetValue(cfg, null);
                return value is int ? (int)value : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public static bool SetLibraryConnections(ServerConfiguration cfg, int value)
        {
            if (cfg == null || LibraryConnections == null || !LibraryConnections.CanWrite)
            {
                return false;
            }

            try
            {
                LibraryConnections.SetValue(cfg, value, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
