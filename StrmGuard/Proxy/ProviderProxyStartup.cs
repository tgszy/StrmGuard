using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;

namespace StrmGuard.Proxy
{
    /// <summary>
    /// 启动期把代理作用范围铺到内置元数据获取器。
    ///
    /// 为什么需要「启动时 + 稍后各来一次」：
    ///   Emby 启动过程中 ProviderManager 的元数据获取器数组可能是先空、后填充的；
    ///   插件被加载时立刻补丁有可能落到一批随后被替换掉的瞬时实例上。
    ///   所以启动时补一次，30 秒、2 分钟各再补一次（幂等，重复调用不会套第二层），
    ///   之后每次刮削任务开始、每次保存配置、每次点「应用到内置元数据获取器」都会再补一次。
    /// </summary>
    public class ProviderProxyStartup : IServerEntryPoint
    {
        private readonly IApplicationHost _appHost;
        private readonly IProviderManager _providerManager;
        private readonly ILogger _logger;

        private CancellationTokenSource _cts;

        public ProviderProxyStartup(IApplicationHost appHost, IProviderManager providerManager, ILogger logger)
        {
            _appHost = appHost;
            _providerManager = providerManager;
            _logger = logger;
        }

        public void Run()
        {
            ProviderProxy.Apply(_appHost, _providerManager, _logger, "startup");

            try
            {
                _cts = new CancellationTokenSource();
                var token = _cts.Token;

                Task.Run(async () =>
                {
                    var delays = new[] { 30, 90, 180 };
                    foreach (var seconds in delays)
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        ProviderProxy.Apply(_appHost, _providerManager, _logger, "startup+" + seconds + "s");
                    }
                });
            }
            catch (Exception ex)
            {
                _logger?.Debug("STRM Guard: 内置元数据获取器代理补丁排程失败 - " + ex.Message);
            }
        }

        public void Dispose()
        {
            try
            {
                if (_cts != null)
                {
                    _cts.Cancel();
                    _cts.Dispose();
                    _cts = null;
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
