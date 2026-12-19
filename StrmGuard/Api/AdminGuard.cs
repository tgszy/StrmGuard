using System;
using System.Linq;
using System.Text.RegularExpressions;
using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using MediaBrowser.Model.Services;

namespace StrmGuard.Api
{
    /// <summary>
    /// 管理员闸门。
    /// Emby 的 [Authenticated] 只校验「token 有效」，任意普通账号都能通过，
    /// 而本插件的接口全是管理动作（跑任务、清缓存、改媒体库/服务端设置、写全站 CSS），
    /// 所以额外按 token 反查用户，再判定 Policy.IsAdministrator。
    /// </summary>
    public static class AdminGuard
    {
        private static IUserManager _users;
        private static IAuthenticationRepository _authRepo;

        /// <summary>插件服务构造时用注入的实例绑定（首选路径）。</summary>
        public static void Bind(IUserManager userManager, IAuthenticationRepository authRepo)
        {
            if (userManager != null)
            {
                _users = userManager;
            }

            if (authRepo != null)
            {
                _authRepo = authRepo;
            }
        }

        /// <summary>
        /// 启动时探测一次：容器导出里到底有没有这两个服务。
        /// 只写日志、不参与判定，用来区分「4.9 能导出 / 4.10 不导出」这类版本差异。
        /// </summary>
        public static void ProbeExports(IApplicationHost host)
        {
            var users = "跳过";
            var repo = "跳过";

            try
            {
                users = host != null && host.GetExports<IUserManager>().Any() ? "有" : "无";
            }
            catch (Exception ex)
            {
                users = "异常:" + ex.Message;
            }

            try
            {
                repo = host != null && host.GetExports<IAuthenticationRepository>().Any() ? "有" : "无";
            }
            catch (Exception ex)
            {
                repo = "异常:" + ex.Message;
            }

            if (Plugin.Log != null)
            {
                Plugin.Log.Info("STRM Guard: 容器导出探测 - IUserManager=" + users +
                                "，IAuthenticationRepository=" + repo);
            }
        }

        /// <summary>兜底：从容器导出里取（4.10 上导出列表里没有这两项，通常走不到）。</summary>
        public static void Bind(IApplicationHost host)
        {
            try
            {
                if (host == null)
                {
                    return;
                }

                if (_users == null)
                {
                    _users = host.GetExports<IUserManager>().FirstOrDefault();
                }

                if (_authRepo == null)
                {
                    _authRepo = host.GetExports<IAuthenticationRepository>().FirstOrDefault();
                }
            }
            catch (Exception ex)
            {
                if (Plugin.Log != null)
                {
                    Plugin.Log.Warn("STRM Guard: 绑定鉴权服务失败 - " + ex.Message);
                }
            }
        }

        /// <summary>返回 null 表示是管理员，可以放行；否则返回拒绝原因。</summary>
        public static string Check(IRequest req)
        {
            if (req == null)
            {
                return "请求上下文为空";
            }

            if (_users == null || _authRepo == null)
            {
                return "鉴权服务未就绪";
            }

            try
            {
                var token = ExtractToken(req);
                if (string.IsNullOrEmpty(token))
                {
                    return "缺少访问令牌";
                }

                var query = new AuthenticationInfoQuery
                {
                    AccessToken = token,
                    IsActive = true,
                    Limit = 1
                };

                var result = _authRepo.Get(query);
                var info = result == null || result.Items == null
                    ? null
                    : result.Items.FirstOrDefault(x => x != null && x.IsActive);

                if (info == null || info.UserId <= 0)
                {
                    // 能走到这里说明 Emby 的 [Authenticated] 已经认可了这个令牌，
                    // 但它不在「用户令牌表」里 —— 这是后台生成的 API Key。
                    // API Key 在 Emby 权限模型里本身就是管理员级凭据（对所有管理接口放行），
                    // 插件面板的 curl/脚本也一直用它，所以这里按管理员放行并留痕。
                    if (Plugin.Log != null)
                    {
                        Plugin.Log.Info("STRM Guard: 按 API Key 放行管理接口 " +
                                        (req == null ? "?" : req.PathInfo));
                    }

                    return null;
                }

                // AuthenticationInfo.UserId 是 Emby 的内部自增 Id（long），不是 GUID
                var user = _users.GetUserById(info.UserId);
                if (user == null)
                {
                    return "用户不存在";
                }

                if (user.Policy == null || !user.Policy.IsAdministrator)
                {
                    return "需要 Emby 管理员权限（当前账号 " + user.Name + "）";
                }

                return null;
            }
            catch (Exception ex)
            {
                return "鉴权异常：" + ex.Message;
            }
        }

        /// <summary>从请求里取 Emby 访问令牌，兼容面板、curl 和客户端三种带法。</summary>
        public static string ExtractToken(IRequest req)
        {
            var token = Header(req, "X-Emby-Token")
                        ?? Header(req, "X-MediaBrowser-Token")
                        ?? Header(req, "X-Emby-Authorization-Token");

            if (!string.IsNullOrEmpty(token))
            {
                return token.Trim();
            }

            try
            {
                token = req.QueryString == null ? null : req.QueryString["api_key"];
                if (!string.IsNullOrEmpty(token))
                {
                    return token.Trim();
                }

                token = req.QueryString == null ? null : req.QueryString["X-Emby-Token"];
                if (!string.IsNullOrEmpty(token))
                {
                    return token.Trim();
                }
            }
            catch (Exception)
            {
            }

            try
            {
                // Authorization: MediaBrowser Client="...", Device="...", Token="xxxx"
                var auth = req.Authorization;
                if (!string.IsNullOrEmpty(auth))
                {
                    var m = Regex.Match(auth, "Token\\s*=\\s*\"?([^\"',\\s]+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        return m.Groups[1].Value.Trim();
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static string Header(IRequest req, string name)
        {
            try
            {
                return req.Headers == null ? null : req.Headers[name];
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
