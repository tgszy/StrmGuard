// STRM Guard 配置页控制器（Emby 4.9 / 4.10 通用写法）
// 6 个页签：home（StrmGuard）/ probe（媒体信息探测）/ scrape（刮削源管理）/
//          library（媒体库设置）/ health（服务端优化）/ lab（实验性功能）
// 关键点：
//   1) 不要自己 require baseView。Emby 的 viewmanager 有个 addMethodsToPluginControllerFactory()，
//      当控制器原型上缺少 onResume / onPause 时，它会自动用 baseview 把工厂包一层，
//      这样不用猜模块 id（'baseView' 在 4.10 里并不是一个注册过的模块名，写了会 404）。
//   2) 工厂在视图已经插进 DOM 之后才被 new，所以在构造函数里直接初始化是安全的。
//   3) 所有查询都收敛到当前 view 上，避免多个视图实例之间串号（原来用 document 全局查，退出再进会拿到旧节点）。
define([], function () {
    'use strict';

    var currentView = null;
    var delegateBound = false;

    // 页面元素：优先当前视图里的那份；拿不到就退回整页搜索（取最后一个，避免退出再进命中旧节点）
    // ⚠ Emby 的 viewmanager.normalizeNewView 会把 options.view 换成 div[data-role="page"] 节点本身，
    //   也就是控制器拿到的 view === #StrmGuardPage。此时 querySelector('#StrmGuardPage') 只查子节点，
    //   永远返回 null —— 之前整个 initPage 就是在这里静默 return，页签/按钮全哑。必须先判自身。
    function pageEl() {
        if (currentView) {
            if (currentView.id === 'StrmGuardPage') { return currentView; }
            if (currentView.querySelector) {
                var p = currentView.querySelector('#StrmGuardPage');
                if (p) { return p; }
            }
        }
        var all = document.querySelectorAll('#StrmGuardPage');
        return all.length ? all[all.length - 1] : null;
    }
    function $id(id) { var p = pageEl(); return p ? p.querySelector('#' + id) : null; }
    function $$(selector) {
        var p = pageEl();
        return p ? Array.prototype.slice.call(p.querySelectorAll(selector)) : [];
    }

    // 返回值：true = 已初始化（含「已初始化过」），false = 页面节点还没进 DOM，需要重试
    function initPage() {
        var page = pageEl();
        if (!page) { return false; }
        if ($id('sgInitFlag')) { return true; }
        var flag = document.createElement('div');
        flag.id = 'sgInitFlag';
        flag.style.display = 'none';
        page.appendChild(flag);

        var alive = $id('sgAlive');
        if (alive) { alive.textContent = '脚本已执行（STRM Guard 页面就绪）'; }

        // ────────────────────────────────────────────────────────────────
        // 0.1.31：统一 HTML 清洗。
        // 页面里 32 处 innerHTML 拼接的数据源包含「strm 文件名 / 网盘目录名 / 服务端返回的
        // message 与 LastError」——这些内容可以被分享链接的提供方控制，直接拼进 innerHTML
        // 就是存储型 XSS（管理员一开页面脚本就在同源下执行）。这里在赋值前统一过一遍：
        //   去掉 script/iframe/object/embed/style/link/meta/base/form/svg/math
        //   去掉所有 on* 事件属性与 javascript: 伪协议
        // ────────────────────────────────────────────────────────────────
        function sgClean(v) {
            if (typeof v !== 'string' || v.length === 0) { return v; }
            return v
                .replace(/<\s*(script|iframe|object|embed|link|style|meta|base|form|svg|math)\b[\s\S]*?<\s*\/\s*\1\s*>/gi, '')
                .replace(/<\s*(script|iframe|object|embed|link|style|meta|base|form|svg|math)\b[^>]*\/?>/gi, '')
                .replace(/\son[a-z]+\s*=\s*("[^"]*"|'[^']*'|[^\s>]+)/gi, '')
                .replace(/\sstyle\s*=\s*("[^"]*(expression|javascript)\s*:[^"]*"|'[^']*(expression|javascript)\s*:[^']*')/gi, '')
                .replace(/(href|src|xlink:href)\s*=\s*("\s*javascript:[^"]*"|'\s*javascript:[^']*'|javascript:[^\s>]*)/gi, '$1="#"');
        }

        var pluginId = '9f2c1d5a-6b34-4c8e-9a11-7d3f0c2b6a41';
        var boolFields = ['EnableInventory', 'EnableProbe', 'EnableScrape', 'EnableSubtitle', 'EnableSourceOverride',
            'ReportFileSystemChanged', 'QueueFullLibraryScan', 'DeleteMissingItems', 'ValidateStrmTargets',
            'QuietHoursEnabled', 'ProbeOnlyMissingStreams', 'WriteNfo', 'DownloadImages',
            'OverwriteExistingNfo', 'OverwriteExistingPoster', 'SubtitleSkipIfExists', 'SubtitleConvertToUtf8',
            'EnableMediaInfoCache', 'MediaInfoRestoreBeforeProbe', 'EnableMultiVersion', 'MultiVersionDryRun',
            'MultiVersionRenameCompanions', 'EnablePosterFill', 'PauseOnPlayback', 'EnableMaintenance',
            'EnableDouban', 'DoubanFetchDetail', 'EnableOmdb', 'EnableFanart', 'PreferFanartBackdrop',
            'WriteClearlogo', 'OutboundProxyEnabled', 'ScrapeSkipLocalNfo', 'EnableEpisodeGroup',
            'TmdbKeyPoolEnabled', 'OpenSubtitlesKeyPoolEnabled', 'FanartKeyPoolEnabled', 'OmdbKeyPoolEnabled',
            'DoubanIdentityPoolEnabled', 'DoubanOnlyWhenMissing',
            'EnablePinyinSort', 'PinyinSortOverwrite', 'StorageCleanupEnabled'];
        // 每个数字框的合法区间，与服务端 PluginConfiguration.Sanitize() 的夹值一一对应。
        // 好处：越界值在输入框失焦时就被纠回来，不会等到保存后才发现「填了 999 实际生效 600」。
        var fieldRanges = {
            InventoryBatchSize: [10, 5000],
            InventoryBatchDelayMs: [0, 60000],
            PerHostRequestsPerMinute: [1, 600],
            StrictHostRequestsPerMinute: [1, 120],
            PerHostConcurrency: [1, 8],
            RequestTimeoutMs: [1000, 300000],
            BreakerFailureThreshold: [1, 100],
            BreakerCooldownSeconds: [10, 86400],
            QuietHoursStartHour: [0, 23],
            QuietHoursEndHour: [0, 23],
            ProbePerMinute: [1, 120],
            ProbeMaxPerRun: [1, 20000],
            ProbeTimeoutSeconds: [5, 600],
            ProbeRetryHours: [0, 720],
            ScrapePerMinute: [1, 600],
            ScrapeConcurrency: [1, 8],
            ScrapeMaxPerRun: [1, 20000],
            ScrapeSeriesPerRun: [0, 5000],
            ScrapeSeriesRetryHours: [0, 720],
            SubtitlePerMinute: [1, 120],
            MediaInfoCachePerRun: [1, 20000],
            PosterFillPerRun: [1, 20000],
            DoubanPerMinute: [1, 120],
            StorageReportKeepDays: [1, 3650],
            StorageMaxMb: [10, 10240],
            DoubanMaxEntries: [100, 500000]
        };

        function bindFieldRanges() {
            numberFields.forEach(function (f) {
                var input = $id(f);
                var range = fieldRanges[f];
                if (!input || !range) { return; }
                input.setAttribute('min', String(range[0]));
                input.setAttribute('max', String(range[1]));
                var fix = function () {
                    var n = parseInt(String(input.value || '').replace(/[^0-9-]/g, ''), 10);
                    if (isNaN(n)) { n = range[0]; }
                    if (n < range[0]) { n = range[0]; }
                    if (n > range[1]) { n = range[1]; }
                    if (String(n) !== String(input.value)) {
                        input.value = n;
                        input.classList.add('sg-field-fixed');
                        setTimeout(function () { input.classList.remove('sg-field-fixed'); }, 1200);
                    }
                };
                input.addEventListener('blur', fix);
                input.addEventListener('change', fix);
            });
        }

        // 高风险动作统一二次确认：0.1.31 之前整个页面一次 confirm 都没有，误点就直接写库
        // 页面内二次确认：第一次点只在状态条提示，3 秒内再点同一处才真执行。
        // 不用 window.confirm —— 移动端 WebView、iOS 内嵌页、Chrome「阻止此页面创建更多对话框」
        // 都会把它静默吞掉，用户看到的是「点了完全没反应」，且不给任何提示。
        var sgPending = {};
        function sgConfirm(message, key) {
            var k = key || message;
            var now = new Date().getTime();
            if (sgPending[k] && (now - sgPending[k]) < 3000) {
                delete sgPending[k];
                setStatus('');
                return true;
            }
            sgPending[k] = now;
            setTimeout(function () {
                if (sgPending[k] && (new Date().getTime() - sgPending[k]) >= 3000) { delete sgPending[k]; }
            }, 3200);
            setStatus(message + '（3 秒内再点一次就执行）', 'warn');
            return false;
        }

        var numberFields = ['InventoryBatchSize', 'InventoryBatchDelayMs', 'PerHostRequestsPerMinute',
            'StrictHostRequestsPerMinute', 'PerHostConcurrency', 'RequestTimeoutMs', 'BreakerFailureThreshold',
            'BreakerCooldownSeconds', 'QuietHoursStartHour', 'QuietHoursEndHour', 'ProbePerMinute',
            'ProbeMaxPerRun', 'ProbeTimeoutSeconds', 'ProbeRetryHours', 'ScrapePerMinute', 'ScrapeConcurrency', 'ScrapeMaxPerRun', 'ScrapeSeriesPerRun', 'ScrapeSeriesRetryHours', 'EpisodeGroupType', 'SubtitlePerMinute', 'MediaInfoCachePerRun', 'PosterFillPerRun',
            'DoubanPerMinute', 'StorageReportKeepDays', 'StorageMaxMb', 'DoubanMaxEntries'];
        var textFields = ['StrmRoots', 'ExcludeFolders', 'StrictHosts', 'TmdbApiKey', 'TmdbLanguage',
            'TmdbFallbackLanguage', 'PosterSize', 'BackdropSize', 'OpenSubtitlesApiKey',
            'SubtitleLanguages',
            'OmdbApiKey', 'FanartApiKey', 'TmdbApiBase', 'TmdbImageBase', 'OutboundProxyUrl', 'OutboundProxyMode', 'OutboundProxyHosts', 'MultiVersionMode', 'ProbeToolPath',
            'TmdbApiKeys', 'OpenSubtitlesApiKeys', 'FanartApiKeys', 'OmdbApiKeys',
            'ScrapeSeriesScopes', 'ScrapeLanguages', 'DoubanCookies', 'EpisodeGroupId'];

        // 剧集刮削范围 / 语言：勾选顺序即优先级，最终存成逗号串（0.1.23）
        var langOrder = [];

        function renderLangOrder() {
            var hidden = $id('ScrapeLanguages');
            var box = $id('sgLangOrder');
            if (hidden) { hidden.value = langOrder.join(','); }
            if (box) {
                box.innerHTML = sgClean(langOrder.length
                    ? '已选顺序：<b>' + langOrder.join(' › ') + '</b>（第一项为主语言，其余按顺序兜底）'
                    : '还没选语言，默认按 zh-CN › zh-TW › en-US 走');
            }
        }

        function pullScopeUi() {
            var hidden = $id('ScrapeLanguages');
            var parts = (hidden && hidden.value ? hidden.value : '').split(',');
            langOrder = [];
            parts.forEach(function (v) {
                v = (v || '').trim();
                if (v && langOrder.indexOf(v) < 0) { langOrder.push(v); }
            });
            var nodes = document.querySelectorAll('#sgLangPick input.sg-lang');
            for (var i = 0; i < nodes.length; i++) {
                nodes[i].checked = langOrder.indexOf(nodes[i].value) >= 0;
                if (nodes[i].parentNode) { nodes[i].parentNode.className = nodes[i].checked ? 'on' : ''; }
            }
            renderLangOrder();
            var scopes = ($id('ScrapeSeriesScopes') || {}).value || '';
            var picked = scopes.split(',');
            var snodes = document.querySelectorAll('#sgScopePick input.sg-sscope');
            for (var j = 0; j < snodes.length; j++) {
                snodes[j].checked = picked.indexOf(snodes[j].value) >= 0;
                if (snodes[j].parentNode) { snodes[j].parentNode.className = snodes[j].checked ? 'on' : ''; }
            }
        }

        function pushScopeUi() {
            var hidden = $id('ScrapeSeriesScopes');
            if (!hidden) { return; }
            var vals = [];
            var snodes = document.querySelectorAll('#sgScopePick input.sg-sscope');
            for (var i = 0; i < snodes.length; i++) {
                if (snodes[i].checked) { vals.push(snodes[i].value); }
            }
            hidden.value = vals.join(',');
        }

        document.addEventListener('change', function (e) {
            var t = e.target;
            if (t && t.classList && t.classList.contains('sg-lang')) {
                var v = t.value;
                if (t.checked) {
                    if (langOrder.indexOf(v) < 0) { langOrder.push(v); }
                } else {
                    var idx = langOrder.indexOf(v);
                    if (idx >= 0) { langOrder.splice(idx, 1); }
                }
                if (t.parentNode) { t.parentNode.className = t.checked ? 'on' : ''; }
                renderLangOrder();
            }
            if (t && t.classList && t.classList.contains('sg-sscope')) {
                if (t.parentNode) { t.parentNode.className = t.checked ? 'on' : ''; }
                pushScopeUi();
            }
        });

        // ─────────────── 按钮反馈气泡 ───────────────
        // 以前只有每个区块自己的状态行，点「全选 / 选库 / 刷新」这类按钮时页面几乎没动静，
        // 分不清是没点上还是已经执行了。这里给每个按钮都挂一条右下角提示：
        // 点下去先报「在做什么」（run），完成后由 setStatus / sgXxxMsg 报结果（ok / err / warn）。
        var sgToastLast = { text: '', at: 0 };
        // 页面初始化阶段（自动读配置、自动扫抽屉）不弹气泡，否则一进来就糊一脸
        var sgQuiet = true;
        function sgToast(msg, kind) {
            if (!msg) { return; }
            var text = String(msg).replace(/\s+/g, ' ').trim();
            if (!text) { return; }
            var now = Date.now();
            // 同一条消息 1.2 秒内只弹一次，连点不会刷屏
            if (sgToastLast.text === text && now - sgToastLast.at < 1200) { return; }
            sgToastLast.text = text;
            sgToastLast.at = now;

            var box = document.getElementById('sgToastBox');
            if (!box) {
                box = document.createElement('div');
                box.id = 'sgToastBox';
                document.body.appendChild(box);
            }

            var k = kind || 'ok';
            // 同一类里「在做什么」只保留最新一条，避免堆积
            if (k === 'run') {
                Array.prototype.slice.call(box.querySelectorAll('.sg-toast.sg-run')).forEach(function (n) {
                    box.removeChild(n);
                });
            }

            var el = document.createElement('div');
            el.className = 'sg-toast sg-' + k;
            var ico = document.createElement('span');
            ico.className = 'sg-toast-ico';
            ico.textContent = ({ ok: '✓', err: '✕', warn: '!', run: '›' })[k] || '·';
            var txt = document.createElement('span');
            txt.className = 'sg-toast-txt';
            txt.textContent = text;
            el.appendChild(ico);
            el.appendChild(txt);
            box.appendChild(el);

            while (box.children.length > 3) { box.removeChild(box.firstChild); }

            var life = (k === 'err' || k === 'warn') ? 4200 : 2400;
            setTimeout(function () {
                el.style.transition = 'opacity .2s, transform .2s';
                el.style.opacity = '0';
                el.style.transform = 'translateY(4px)';
                setTimeout(function () { if (el.parentNode) { el.parentNode.removeChild(el); } }, 220);
            }, life);
        }

        // 按钮包装：统一先给「正在做什么」，异常也一定能落到提示上
        function sgBind(btn, doing, fn) {
            if (!btn) { return; }
            btn.onclick = function (ev) {
                if (doing) { sgToast(doing, 'run'); }
                try {
                    return fn.call(this, ev);
                } catch (err) {
                    sgToast((doing || '这个操作') + '失败：' + ((err && err.message) || err), 'err');
                }
            };
        }

        // 状态文字按语气归类：失败/错误红、提醒黄、进行中蓝、其它绿
        function sgTone(text, tone) {
            var t = String(text || '');
            if (tone === 'warn') { return 'warn'; }
            if (t.indexOf('失败') >= 0 || t.indexOf('错误') >= 0 || t.indexOf('不可用') >= 0) { return 'err'; }
            if (/…$/.test(t)) { return 'run'; }
            return 'ok';
        }

        function setStatus(text, tone) {
            var node = $id('sgStatus');
            if (!node) { return; }
            node.textContent = text || '';
            if (tone === 'warn') { node.classList.add('sg-warn'); }
            else { node.classList.remove('sg-warn'); }
            // 状态行同时弹一条气泡，保证「点了按钮一定有反馈」
            if (!sgQuiet) { sgToast(text, sgTone(text, tone)); }
        }

        function load() {
            setStatus('读取配置…');
            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                boolFields.forEach(function (f) {
                    var input = $id(f);
                    if (input) { input.checked = config[f] === true || config[f] === 'true'; }
                });
                numberFields.forEach(function (f) {
                    var input = $id(f);
                    if (input && config[f] !== undefined && config[f] !== null) { input.value = config[f]; }
                });
                textFields.forEach(function (f) {
                    var input = $id(f);
                    if (input && config[f] !== undefined && config[f] !== null) { input.value = config[f]; }
                });
                pullScopeUi();
                pullPluginSubLang();
                setStatus('配置已载入');
                syncPools();
            }, function () {
                setStatus('读取配置失败');
            });
        }

        function save(silent) {
            if (!silent) { setStatus('保存中…'); }
            return ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                boolFields.forEach(function (f) {
                    var input = $id(f);
                    if (input) { config[f] = input.checked; }
                });
                numberFields.forEach(function (f) {
                    var input = $id(f);
                    if (input) { config[f] = parseInt(input.value, 10) || 0; }
                });
                textFields.forEach(function (f) {
                    var input = $id(f);
                    if (input) { config[f] = input.value; }
                });

                return ApiClient.updatePluginConfiguration(pluginId, config).then(function (result) {
                    Dashboard.processPluginConfigurationUpdateResult(result);
                    if (!silent) { setStatus('已保存（部分改动需重启 Emby 生效）'); }
                    syncPools();
                    loadLibraries();
                    // 代理开关/地址变了就重新覆盖一遍内置元数据获取器：开了打补丁，关了还原直连
                    applyProviderProxy(true);
                }, function () {
                    if (!silent) { setStatus('保存失败'); }
                });
            });
        }

        // ─────────────── 服务端优化 + 运行状态 ───────────────

        // 上一次渲染的 hosts 快照。0.1.31 修：以前存在 tbody 的 data-key 属性上，
        // 但 Emby 的视图重进/重注入会让同一个 tbody 被新旧两套页面逻辑同时摸，
        // 属性对不上就会出现「占位行 + 数据行同时留着」。改成闭包变量自己记，谁渲染谁负责。
        var sgHostKey = null;

        function refreshStatus() {
            // 带时间戳：/StrmGuard/Status 的响应没有 Cache-Control/ETag，浏览器会按启发式缓存整份 JSON，
            // 结果「清空计数」「跑完任务」之后页面还显示旧数据，看着像没生效。
            var url = ApiClient.getUrl('StrmGuard/Status');
            url += (url.indexOf('?') >= 0 ? '&' : '?') + '_=' + new Date().getTime();
            ApiClient.getJSON(url).then(function (data) {
                var t = data.totals || {};
                var totals = $id('sgTotals');
                if (totals) {
                    totals.textContent =
                        '记录 ' + (t.records || 0) + ' 条｜正常 ' + (t.ok || 0) + '｜死链 ' + (t.dead || 0) +
                        '｜已探测 ' + (t.probed || 0) + '｜已刮削 ' + (t.scraped || 0) + '｜已配字幕 ' + (t.subtitled || 0) +
                        '｜静默时段' + ((data.quietHours && data.quietHours.active) ? '生效中' : '未生效');
                }

                var win = $id('sgHostWindow');
                if (win) {
                    var c = data.counters || null;
                    // 轮询每 20 秒会来一次，文案没变就不动，免得秒针一样地闪。
                    var winTxt = c
                        ? ('本轮统计范围：' + c.startLocal + (c.tzOffset ? '（UTC' + c.tzOffset + '）' : '') +
                            ' 起 → ' + c.nowLocal + '（已累计 ' + c.hours + ' 小时，Emby 重启或点「清空计数」后重新开始）')
                        : '';
                    if (win.textContent !== winTxt) { win.textContent = winTxt; }
                }

                var tbody = $id('sgHosts');
                if (!tbody) { return; }
                // 轮询是定时的，数据没变就别重建 DOM，否则正在看表的时候行会被反复替换（选中、滚动位置都会丢）
                var hosts = data.hosts || [];
                var hostKey = JSON.stringify(hosts);
                if (sgHostKey === hostKey) { return; }
                sgHostKey = hostKey;
                while (tbody.firstChild) { tbody.removeChild(tbody.firstChild); }
                if (!hosts.length) {
                    // 重启后、清空后、还没跑过任务时是空表，留一行说明比一片空白好排查
                    var empty = document.createElement('tr');
                    empty.innerHTML = sgClean('<td colspan="8">还没有请求记录。跑一次「立即执行」里的任务（或等定时任务触发）就会出现在这里。</td>');
                    tbody.appendChild(empty);
                }
                hosts.forEach(function (h) {
                    var tr = document.createElement('tr');
                    tr.innerHTML = sgClean('<td>' + h.Host + '</td><td>' + h.LimitPerMinute + '</td><td>' + h.Requests +
                        '</td><td>' + (h.Proxied || 0) + '</td><td>' + h.Failures + '</td><td>' + h.BreakerTrips +
                        '</td><td>' + h.CooldownRemainingSeconds + '</td><td>' + (h.LastError || '') + '</td>');
                    tbody.appendChild(tr);
                });
            }, function () {
                setStatus('状态接口不可用');
            });
        }

        function runTask(name, label) {
            // label 是按钮上给人看的字（「补缺失海报」），name 是接口用的内部名（poster）。
            // 确认提示里不能直接拼 name，否则用户看到「将立即开始 poster」，不知道是什么。
            var shown = label || name;
            // 这里的提示由 sgConfirm 自己写进状态条，不要再覆盖成「已取消」，
            // 否则用户只看到「已取消」，看不到「3 秒内再点一次就执行」。
            if (!sgConfirm('将立即开始「' + shown + '」，过程会读写媒体库和网盘文件，确定现在执行？', 'run:' + name)) {
                return;
            }
            setStatus('已提交任务：' + shown);
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('StrmGuard/Run'),
                data: JSON.stringify({ Task: name }),
                contentType: 'application/json'
            }).then(function () {
                setTimeout(refreshStatus, 1500);
            });
        }

        function reset(what) {
            var label = what === 'failed' ? '失败条目' : (what === 'breakers' ? '熔断器' : what);
            if (!sgConfirm('确定重置' + label + '？' + (what === 'breakers' ? '重置后失败的域名会立刻重新放行。' : ''), 'reset:' + what)) {
                return;
            }
            setStatus('重置中：' + label);
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('StrmGuard/Reset'),
                data: JSON.stringify({ What: what }),
                contentType: 'application/json'
            }).then(function (r) {
                if (r && typeof r.affected === 'number') {
                    setStatus('已重置' + label + '：影响 ' + r.affected + ' 条记录' +
                        (what === 'failed' ? '，可以点「刮削」立即重试' : ''));
                }
                refreshStatus();
            });
        }

        // 一键导出诊断：服务端只读汇总（Key 已脱敏），存成 json 直接发出去求助
        function exportDiagnostics() {
            setStatus('正在生成诊断…');
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Diagnostics')).then(function (data) {
                var blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json;charset=utf-8' });
                var a = document.createElement('a');
                a.href = URL.createObjectURL(blob);
                a.download = 'StrmGuard-diagnostic-' + new Date().toISOString().slice(0, 10) + '.json';
                document.body.appendChild(a);
                a.click();
                setTimeout(function () {
                    URL.revokeObjectURL(a.href);
                    if (a.parentNode) { a.parentNode.removeChild(a); }
                }, 1000);
                setStatus('诊断已导出（Key 已脱敏，可直接分享）');
            }, function () {
                setStatus('诊断接口不可用，查看 Emby 日志');
            });
        }

        function loadHealth() {
            var health = $id('sgHealth');
            if (health) { health.textContent = '读取 Emby 服务端参数…'; }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Server')).then(function (d) {
                if (health) {
                    health.textContent =
                        'CPU ' + (d.cpu || '?') + ' 核｜可用内存 ' + (d.memory.totalAvailableMb || '?') + ' MB｜进程工作集 ' +
                        d.memory.workingSetMb + ' MB｜托管堆 ' + d.memory.managedHeapMb + ' MB｜library.db ' +
                        d.storage.libraryDbMb + ' MB｜cache 目录 ' + d.storage.cacheMb + ' MB';
                }
                var tbody = $id('sgHealthRows');
                if (tbody) {
                    tbody.innerHTML = sgClean('');
                    (d.items || []).forEach(function (i) {
                        var tr = document.createElement('tr');
                        var mode = i.applyMode || '立即';
                        var tagCls = mode === '重启' ? 'sg-tag-reboot' : 'sg-tag-now';
                        tr.innerHTML = sgClean('<td>' + i.label + '</td><td>' + i.current + '</td><td>' + i.recommended +
                            '</td><td><span class="sg-tag ' + tagCls + '">' + mode + '</span></td><td>' + (i.reason || '') + '</td>');
                        tbody.appendChild(tr);
                    });
                }
                var warn = $id('sgHealthWarn');
                if (warn) { warn.textContent = (d.warnings || []).join('；'); }
                if (!sgQuiet) {
                    sgToast('体检完成：' + (d.items || []).length + ' 项参数' +
                        ((d.warnings || []).length ? ('，' + (d.warnings || []).length + ' 项提醒') : ''),
                        (d.warnings || []).length ? 'warn' : 'ok');
                }
            }, function () {
                if (health) { health.textContent = '体检接口不可用（需要 Emby 4.9+ 且已登录管理员）'; }
                sgToast('体检失败：接口不可用（需要 Emby 4.9+ 且已登录管理员）', 'err');
            });
        }

        // 0.1.29 关键修复：Emby 4.10 的 ApiClient.ajax 在某些版本里 resolve 的不是 body，
        // 而是 jqXHR / Response（带 status:200，没有我们的字段），结果所有 POST 都读不到数据：
        // 代理测试显示「HTTP 200 没走代理」、元数据获取器保存没反馈、应用到内置元数据获取器「没有返回信息」——
        // 全是这一个根因。这里改成自己发 fetch 并显式取 text 再 parse，绕开包装层。
        function parseBody(txt, code) {
            var s = (txt || '').trim();
            if (!s) { return null; }
            try { return JSON.parse(s); } catch (e) { return { status: code || 0, message: s.substring(0, 300) }; }
        }

        function unwrapResult(r, code) {
            if (r === null || r === undefined) { return null; }
            if (typeof r === 'string') { return parseBody(r, code); }
            if (typeof r !== 'object') { return r; }
            if (r.responseJSON) { return r.responseJSON; }                       // jqXHR 已解析
            if (typeof r.responseText === 'string' && r.responseText) {          // jqXHR 未解析
                return parseBody(r.responseText, r.status);
            }
            if (typeof r.text === 'function') {                                  // fetch Response
                return r.text().then(function (t) { return parseBody(t, r.status); });
            }
            return r;
        }

        function serverPost(path, body) {
            var url = ApiClient.getUrl(path);
            var payload = JSON.stringify(body || {});

            var token = '';
            try { token = ApiClient.accessToken ? (ApiClient.accessToken() || '') : ''; } catch (e) { token = ''; }

            // 拿不到 token 就别硬发 fetch（会 401），退回 Emby 自己的 ajax（它会自动补 token）
            if (typeof window.fetch === 'function' && token) {
                var headers = { 'Content-Type': 'application/json', 'Accept': 'application/json', 'X-Emby-Token': token };

                return fetch(url, {
                    method: 'POST',
                    headers: headers,
                    body: payload,
                    credentials: 'same-origin'
                }).then(function (res) {
                    return res.text().then(function (txt) {
                        if (!res.ok) {
                            var parsed = parseBody(txt, res.status);
                            var msg = (parsed && parsed.message) ? parsed.message : ('HTTP ' + res.status);
                            var err = new Error(msg);
                            err.status = res.status;
                            throw err;
                        }
                        return parseBody(txt, res.status);
                    });
                });
            }

            return ApiClient.ajax({
                type: 'POST',
                url: url,
                data: payload,
                contentType: 'application/json'
            }).then(function (r) { return unwrapResult(r, 0); });
        }

        // ─────────────── 自定义抽屉栏（写进 Emby 的自定义 CSS） ───────────────
        // 原理：抽屉每一项是 .navMenuOption，名字挂在内部 .navMenuOption-listItem-content 的 title 上，
        // 所以后端用 :has([title="X"]) 生成 CSS 规则。清单不写死，直接扫当前这台机器真实渲染出来的抽屉，
        // 这样 4.9 / 4.10 / 带小雅偏好设置的魔改镜像都能各列各的，不会出现点了没反应的死项。
        // 读写都走插件自己的 /StrmGuard/Branding：Emby 的 /Branding/Configuration 前端拼出来会被改写成
        // /emby/Brandinguration（404），而且它是整体替换，会连用户手写的 LoginDisclaimer 一起清掉。
        var sgMenuHidden = [];
        var sgMenuTimer = null;

        function sgEsc(v) {
            return String(v === null || v === undefined ? '' : v)
                .replace(/&/g, '&amp;').replace(/"/g, '&quot;')
                .replace(/</g, '&lt;').replace(/>/g, '&gt;');
        }

        function sgHeadText(text) {
            // 分组标题节点的 textContent 会带上展开箭头的图标名（expand_more 之类），去掉再 trim
            return (text || '')
                .replace(/expand_more|expand_less|keyboard_arrow_up|keyboard_arrow_down/g, '')
                .replace(/\s+/g, ' ').trim();
        }

        // 扫当前页面里真实存在的抽屉项，按分组建好清单
        function sgScanDrawer() {
            var root = document.querySelector('.navDrawer') || document;
            var groups = [];
            var loose = [];
            var hit = {};

            Array.prototype.forEach.call(root.querySelectorAll('.navDrawerCollapseSection'), function (sec) {
                var head = sec.querySelector('.navDrawerSectionHeader') || sec.children[0];
                var items = [];
                Array.prototype.forEach.call(sec.querySelectorAll('.navMenuOption-listItem-content'), function (el) {
                    var t = el.getAttribute('title');
                    if (t) { items.push(t); }
                });
                if (items.length) {
                    groups.push({ name: sgHeadText(head ? head.textContent : '') || '其它', items: items });
                    items.forEach(function (t) { hit[t] = true; });
                }
            });

            // 不在任何分组里的（首页 / 搜索这种顶部固定项）
            Array.prototype.forEach.call(root.querySelectorAll('.navMenuOption'), function (el) {
                if (el.closest && el.closest('.navDrawerCollapseSection')) { return; }
                var t = el.querySelector('.navMenuOption-listItem-content');
                var title = t ? t.getAttribute('title') : '';
                if (title && !hit[title]) { loose.push(title); hit[title] = true; }
            });

            return { groups: groups, loose: loose };
        }

        function sgMenuMsgSet(text, warn) {
            var n = $id('sgMenuMsg');
            if (!n) { return; }
            n.textContent = text || '';
            if (warn) { n.classList.add('sg-warn'); } else { n.classList.remove('sg-warn'); }
            if (!sgQuiet) { sgToast(text, warn ? 'warn' : sgTone(text)); }
        }

        function sgMenuRender() {
            var box = $id('sgMenuGrid');
            if (!box) { return; }

            var data = sgScanDrawer();
            var counts = {};
            data.groups.forEach(function (g) { g.items.forEach(function (t) { counts[t] = (counts[t] || 0) + 1; }); });
            data.loose.forEach(function (t) { counts[t] = (counts[t] || 0) + 1; });

            var total = 0;
            var html = '';

            function addGroup(name, items) {
                if (!items.length) { return; }
                html += '<div class="sg-menu-group">' + sgEsc(name) + '（' + items.length + '）</div>';
                items.forEach(function (t) {
                    total++;
                    var on = sgMenuHidden.indexOf(t) >= 0 ? ' checked' : '';
                    var dupe = counts[t] > 1 ? '<span class="sg-menu-dupe" title="同名项共 ' + counts[t] + ' 处，勾上会一起隐藏">×' + counts[t] + '</span>' : '';
                    html += '<label class="sg-menu-item"><input type="checkbox" data-sg-menu="' + sgEsc(t) + '"' + on + '>' +
                        '<span title="' + sgEsc(t) + '">' + sgEsc(t) + '</span>' + dupe + '</label>';
                });
            }

            addGroup('顶部固定项', data.loose);
            data.groups.forEach(function (g) { addGroup(g.name, g.items); });

            box.innerHTML = sgClean(html || '<div class="sg-menu-empty">没扫到抽屉项，点「重新读取」再试一次</div>');

            var tip = $id('sgMenuTip');
            if (tip) {
                tip.textContent = total
                    ? ('共扫到 ' + total + ' 个抽屉入口。带 ×N 的是同名项（N 处共用一个名字），勾上会一起隐藏；隐藏前请别把自己常用的一起藏掉。')
                    : '';
            }

            if (!total && !sgMenuTimer) {
                // 页面刚进来时抽屉可能还没渲染完，隔 1.5 秒补扫一次
                sgMenuTimer = setTimeout(function () { sgMenuTimer = null; sgMenuRender(); }, 1500);
            }

            return total;
        }

        // Emby 前端加载 Branding/Css.css 时带的是固定的 ?v=<服务器版本>：
        // 插件改了 CSS 内容但 URL 不变，浏览器会一直复用缓存里的旧规则（实测普通刷新也不更新）。
        // 这里在每次读取/应用之后，用带时间戳的新 URL 重新挂一份样式表，并摘掉 Emby 原来那份，
        // 保证本页看到的规则一定等于服务端最新值——取消勾选也能立刻恢复显示。
        function sgMenuPreview(titles) {
            var base = String(ApiClient.getUrl('Branding/Css.css') || '').split('?')[0];
            if (!base) { return; }
            Array.prototype.forEach.call(document.querySelectorAll('link[rel="stylesheet"]'), function (l) {
                if ((l.href || '').indexOf('Branding/Css') >= 0) { l.parentNode.removeChild(l); }
            });
            var link = document.createElement('link');
            link.rel = 'stylesheet';
            link.href = base + '?sgv=' + Date.now();
            document.head.appendChild(link);
        }

        function sgMenuLoad() {
            sgMenuRender();
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Branding')).then(function (d) {
                sgMenuHidden = (d && d.hidden) ? d.hidden.slice() : [];
                sgMenuPreview(sgMenuHidden);
                sgMenuRender();
                sgMenuMsgSet(sgMenuHidden.length
                    ? ('已读回 ' + sgMenuHidden.length + ' 个由本插件隐藏的入口')
                    : '当前没有用本插件隐藏任何入口');
            }, function () {
                sgMenuMsgSet('读不到抽屉隐藏状态（StrmGuard/Branding 接口不可用），勾选状态可能不准', true);
            });
        }

        function sgMenuChecked() {
            var out = [];
            $$('#sgMenuGrid input[data-sg-menu]').forEach(function (el) {
                if (el.checked) { out.push(el.getAttribute('data-sg-menu')); }
            });
            return out;
        }

        function sgMenuApply() {
            var titles = sgMenuChecked();
            sgMenuMsgSet('写入中…');
            serverPost('StrmGuard/Branding', { Hidden: titles }).then(function (r) {
                if (r && r.ok === false) {
                    sgMenuMsgSet('写入失败：' + (r.message || '服务端拒绝'), true);
                    return;
                }
                sgMenuHidden = (r && r.hidden) ? r.hidden.slice() : titles.slice();
                sgMenuPreview(sgMenuHidden);
                sgMenuRender();
                sgMenuMsgSet((r && r.message) || ('已隐藏 ' + titles.length + ' 个入口。本页已即时生效；其它页面请按 Ctrl+Shift+R 硬刷新一次'));
            }, function (err) {
                sgMenuMsgSet('写入失败：' + ((err && err.message) || '接口不可用'), true);
            });
        }

        function sgMenuSetAll(on) {
            $$('#sgMenuGrid input[data-sg-menu]').forEach(function (el) { el.checked = on; });
            sgMenuMsgSet(on ? '已全选，点「应用」写入' : '已全不选，点「应用」写回（等于清空本插件的隐藏规则）');
        }

        var menuAll = $id('sgMenuAll');
        if (menuAll) { sgBind(menuAll, '全选抽屉入口（还要点「应用」才写入）', function () { sgMenuSetAll(true); }); }

        var menuNone = $id('sgMenuNone');
        if (menuNone) { sgBind(menuNone, '全不选（点「应用」等于清空本插件的隐藏规则）', function () { sgMenuSetAll(false); }); }

        var menuApply = $id('sgMenuApply');
        if (menuApply) { sgBind(menuApply, '写入抽屉隐藏规则…', sgMenuApply); }

        var menuReload = $id('sgMenuReload');
        if (menuReload) { sgBind(menuReload, '重新读取抽屉入口与已隐藏项…', sgMenuLoad); }

        sgMenuLoad();

        // ─────────────── 存储与缓存清理 ───────────────
        // 表格只读服务端算好的数字，前端不做任何估算 —— 目录大小必须让 C# 去遍历，
        // 浏览器这边没有能力知道容器里的文件系统。
        function sgStorageMsg(text, warn) {
            var node = $id('sgStorageMsg');
            if (!node) { return; }
            node.textContent = text || '';
            if (warn) { node.classList.add('sg-warn'); } else { node.classList.remove('sg-warn'); }
            if (!sgQuiet) { sgToast(text, warn ? 'warn' : sgTone(text)); }
        }

        function sgStorageCell(text) {
            var td = document.createElement('td');
            td.textContent = text == null ? '' : String(text);
            return td;
        }

        // 清理结果先存这里：清理完会立刻重新统计一次，如果不暂存，提示会被「统计时间 xx:xx」
        // 这行汇总文字顶掉，用户点了按钮看不到任何结果。
        var sgStorageResult = null;

        function sgStorageRender(d) {
            var tbody = $id('sgStorageRows');
            if (!tbody) { return; }
            var u = (d && d.usage) || {};

            while (tbody.firstChild) { tbody.removeChild(tbody.firstChild); }

            var rows = [
                ['数据目录总计', (u.totalMb || 0) + ' MB', '—', '—', '上限由下面「数据目录总上限」控制'],
                ['豆瓣元数据缓存', (u.doubanMb || 0) + ' MB', (u.doubanEntries || 0) + ' 条', (u.doubanExpired || 0) + ' 条',
                    '命中缓存 30 天、查不到占位 7 天；超条数上限按最久未访问淘汰'],
                ['体检/多版本报告', (u.reportMb || 0) + ' MB', (u.reportFiles || 0) + ' 个', (u.reportExpired || 0) + ' 个',
                    '按保留天数过期删除，再按总上限从最旧的删'],
                ['状态库 state.xml', (u.stateMb || 0) + ' MB', '—', '—', '永不自动删除（删了等于丢掉全部记录）'],
                ['临时文件 *.tmp', '—', (u.tmpFiles || 0) + ' 个', (u.tmpFiles || 0) + ' 个', '超过 1 小时的写盘残骸自动清掉']
            ];

            rows.forEach(function (r) {
                var tr = document.createElement('tr');
                r.forEach(function (c) { tr.appendChild(sgStorageCell(c)); });
                tbody.appendChild(tr);
            });

            var folder = $id('sgStorageFolder');
            if (folder) { folder.textContent = u.dataFolder || '（未知）'; }

            var cfg = (d && d.config) || {};
            if (sgStorageResult) {
                sgStorageMsg(sgStorageResult);
                sgStorageResult = null;
                return;
            }

            sgStorageMsg('清理开关：' + (cfg.enabled ? '开' : '关') +
                '｜保留 ' + (cfg.keepDays || 0) + ' 天' +
                '｜总上限 ' + (cfg.maxMb || 0) + ' MB' +
                '｜豆瓣条目上限 ' + (cfg.doubanMaxEntries || 0) + ' 条' +
                '｜统计时间 ' + new Date().toLocaleTimeString());
        }

        function sgStorageLoad() {
            sgStorageMsg('统计中…');
            var url = ApiClient.getUrl('StrmGuard/Storage');
            url += (url.indexOf('?') >= 0 ? '&' : '?') + '_=' + new Date().getTime();
            ApiClient.getJSON(url).then(function (d) {
                sgStorageRender(d);
            }, function () {
                sgStorageMsg('读不到存储占用（StrmGuard/Storage 接口不可用）', true);
            });
        }

        function sgStorageClean(aggressive) {
            sgStorageMsg(aggressive ? '强制清理中…' : '清理中…');
            serverPost('StrmGuard/Storage/Clean', { Aggressive: !!aggressive }).then(function (r) {
                if (r && r.ok === false) {
                    sgStorageMsg('清理失败：' + (r.message || '服务端拒绝'), true);
                    return;
                }
                sgStorageResult = (r && r.message) || '清理完成';
                sgStorageLoad();
            }, function (err) {
                sgStorageMsg('清理失败：' + ((err && err.message) || '接口不可用'), true);
            });
        }

        var storageClean = $id('sgStorageClean');
        if (storageClean) { sgBind(storageClean, '按保留期清理过期缓存…', function () { sgStorageClean(false); }); }

        var storageCleanAll = $id('sgStorageCleanAll');
        if (storageCleanAll) {
            storageCleanAll.onclick = function () {
                if (!sgConfirm('强制清理会连未过期的缓存一起按上限淘汰，确定？', 'storage:cleanall')) {
                    return;
                }
                sgToast('强制清理：按上限淘汰缓存…', 'run');
                sgStorageClean(true);
            };
        }

        var storageReload = $id('sgStorageReload');
        if (storageReload) { sgBind(storageReload, '重新统计数据目录占用…', sgStorageLoad); }

        sgStorageLoad();

        var hostReset = $id('sgHostReset');
        if (hostReset) {
            hostReset.onclick = function () {
                if (!sgConfirm('确定清空所有域名的请求计数？计数会从 0 重新累计，冷静期与熔断状态也会一起放行。', 'hosts:reset')) {
                    return;
                }
                setStatus('清空计数…');
                serverPost('StrmGuard/Counters/Reset', {}).then(function (r) {
                    setStatus((r && r.message) || '计数已清空');
                    sgHostKey = null;
                    refreshStatus();
                }, function (err) {
                    setStatus('清空失败：' + ((err && err.message) || '接口不可用'), 'warn');
                });
            };
        }

        var healthBtn = $id('sgHealthBtn');
        if (healthBtn) { sgBind(healthBtn, '重新体检服务器状态…', loadHealth); }

        var applyBtn = $id('sgApplyBtn');
        if (applyBtn) {
            applyBtn.onclick = function () {
                setStatus('写入中…');
                serverPost('StrmGuard/Server/Apply', { Vacuum: false }).then(function (r) {
                    var d = typeof r === 'string' ? JSON.parse(r) : r;
                    setStatus((d && d.message) || '已应用');
                    loadHealth();
                });
            };
        }

        var vacuumBtn = $id('sgVacuumBtn');
        if (vacuumBtn) {
            vacuumBtn.onclick = function () {
                sgToast('执行数据库空间回收…', 'run');
                serverPost('StrmGuard/Server/Apply', { Vacuum: true }).then(function (r) {
                    var d = typeof r === 'string' ? JSON.parse(r) : r;
                    setStatus((d && d.applied && d.applied.length) ? d.applied.join('；') : '已安排');
                    loadHealth();
                });
            };
        }

        var gcBtn = $id('sgGcBtn');
        if (gcBtn) {
            gcBtn.onclick = function () {
                setStatus('回收内存…');
                serverPost('StrmGuard/Maintenance', {}).then(function (r) {
                    var d = typeof r === 'string' ? JSON.parse(r) : r;
                    setStatus('回收完成：' + (d.beforeMb || 0) + ' → ' + (d.afterMb || 0) + ' MB（释放 ' + (d.freedMb || 0) + ' MB）');
                });
            };
        }

        // ─────── 功能分区：切页签 / 保存 / 立即执行 ───────
        // 页签只负责显隐面板，页内子导航（chips）已移除，不再做滚动定位。
        function switchTab(key) {
            if (!key) { return; }
            var hit = false;
            $$('.sg-tab').forEach(function (t) {
                if (t.getAttribute('data-tab') === key) { hit = true; t.classList.add('active'); t.setAttribute('aria-selected', 'true'); }
                else { t.classList.remove('active'); t.setAttribute('aria-selected', 'false'); }
            });
            // 老版本存的页签 key 在这版可能不存在，匹配不到就退回首页，否则会一个面板都不显示。
            if (!hit) { switchTab('home'); return; }
            $$('.sg-panel').forEach(function (p) {
                if (p.id === 'sgPanel-' + key) { p.classList.add('active'); }
                else { p.classList.remove('active'); }
            });
            try { sessionStorage.setItem('sgTab', key); } catch (e) { }
        }

        // ─────── 功能分区：保存 / 立即执行 ───────
        // 之前是给每个节点挂 onclick，一旦控制器构造时 HTML 还没进 DOM（或 DOM 被重插）就全哑掉。
        // 改成 document 级事件委托 + 每次查询都重新定位页面节点，两个时序问题一起消掉。
        function onDocClick(ev) {
            var el = ev.target;
            if (!el || !el.closest) { return; }
            if (!el.closest('#StrmGuardPage')) { return; }
            // 任何一次真实点击都算「已经过了自动加载阶段」，之后的反馈一律弹气泡。
            // 不能只靠 pointerdown：键盘回车、辅助工具、脚本触发的 click 都不带 pointerdown。
            sgQuiet = false;

            var tab = el.closest('.sg-tab');
            if (tab) { ev.preventDefault(); switchTab(tab.getAttribute('data-tab')); return; }

            var saveBtn = el.closest('[data-save]');
            if (saveBtn) { ev.preventDefault(); save(); return; }

            var runBtn = el.closest('[data-run]');
            if (runBtn) { ev.preventDefault(); runTask(runBtn.getAttribute('data-run'), runBtn.textContent.trim()); return; }

            var resetBtn = el.closest('[data-reset]');
            if (resetBtn) { ev.preventDefault(); reset(resetBtn.getAttribute('data-reset')); return; }

            // 媒体库多选下拉（媒体库范围）
            var msToggle = el.closest('[data-ms-toggle]');
            if (msToggle) { ev.preventDefault(); togglePicker(msToggle.getAttribute('data-ms-toggle')); return; }

            var msAll = el.closest('[data-ms-all]');
            if (msAll) {
                ev.preventDefault();
                setAllChecks(true);
                commitScope();
                sgToast('已全选媒体库（勾满等于不限制）', 'ok');
                return;
            }

            var msNone = el.closest('[data-ms-none]');
            if (msNone) {
                ev.preventDefault();
                setAllChecks(false);
                commitScope();
                sgToast('已清空媒体库勾选（0 个库等于全部库）', 'ok');
                return;
            }

            // 字幕语言多选下拉
            var subAll = el.closest('[data-sub-all]');
            if (subAll) {
                ev.preventDefault();
                $$('.sg-sublang').forEach(function (b) { b.checked = true; });
                updateSubSummary();
                sgToast('字幕语言已全选', 'ok');
                return;
            }

            var subNone = el.closest('[data-sub-none]');
            if (subNone) {
                ev.preventDefault();
                $$('.sg-sublang').forEach(function (b) { b.checked = false; });
                updateSubSummary();
                sgToast('字幕语言已清空（写入时表示不改库设置）', 'warn');
                return;
            }

            // 通用语言多选下拉：全选 / 清空
            var langAll = el.closest('[data-lang-all]');
            if (langAll) {
                ev.preventDefault();
                $$('.sg-psub').forEach(function (b) { b.checked = true; });
                commitPluginSubLang();
                sgToast('语言已全选', 'ok');
                return;
            }

            var langNone = el.closest('[data-lang-none]');
            if (langNone) {
                ev.preventDefault();
                $$('.sg-psub').forEach(function (b) { b.checked = false; });
                commitPluginSubLang();
                sgToast('语言已清空（回退默认顺序）', 'warn');
                return;
            }

            // 点在下拉外面就收起（通用：页面里每个 .sg-ms 都算一个）
            $$('.sg-ms').forEach(function (wrap) {
                if (wrap.id && !wrap.contains(el)) { togglePicker(wrap.id, false); }
            });
        }

        // 勾选变化后立刻刷新摘要；媒体库范围的勾选会顺手写回服务端（两页共用同一份数据，不写就会不一致）
        function onDocChange(ev) {
            var t = ev.target;
            if (!t || !t.classList) { return; }
            if (t.classList.contains('sg-lib') || t.classList.contains('sg-lib2')) {
                // 关键：先把这个库在两处视图里的勾选状态对齐，再读模型，
                // 否则「表格里取消勾选」会被首页下拉里的旧勾选读回来，看着就是「取消不掉」。
                var id = t.getAttribute('data-id');
                boxEls().forEach(function (b) {
                    if (b.getAttribute('data-id') === id) { b.checked = t.checked; }
                });
                commitScope();
                return;
            }
            if (t.classList.contains('sg-sublang')) {
                updateSubSummary();
            }
            if (t.classList.contains('sg-psub')) {
                commitPluginSubLang();
            }
            if (t.id && (t.id === 'DoubanIdentityPoolEnabled' || /KeyPoolEnabled$/.test(t.id))) {
                syncPools();
            }
            if (t.classList.contains('sg-fetch-on')) {
                var row = t.closest('.sg-fetch-item');
                if (row) {
                    row.setAttribute('data-on', t.checked ? '1' : '0');
                    row.classList.toggle('sg-fetch-off', !t.checked);
                }
                var wrap = t.closest('.sg-fetch');
                if (wrap) { refreshFetcherIdx(wrap); }
            }
        }
        document.addEventListener('change', onDocChange, true);

        if (!delegateBound) {
            delegateBound = true;
            // 用户第一次碰页面就算「已过初始化」，之后的任何反馈都会弹气泡
            document.addEventListener('pointerdown', function () { sgQuiet = false; }, true);
            document.addEventListener('keydown', function () { sgQuiet = false; }, true);
            document.addEventListener('click', onDocClick, true);
        }

        // 上次停在哪一页就还停在哪一页
        try {
            var lastTab = sessionStorage.getItem('sgTab');
            if (lastTab) { switchTab(lastTab); }
        } catch (e) { }

        var reloadBtn = $id('sgReload');
        if (reloadBtn) { sgBind(reloadBtn, '重新读取插件配置…', load); }
        // sgStatusBtn 这个按钮在 0.1.31 改版时并掉了，留着空绑定只会在排查时误导人；
        // 现在「域名请求计数」自带「刷新」按钮，另外补一个 20 秒的低频轮询，
        // 因为 /Status 没有 ETag，触发轮询必须带时间戳（refreshStatus 里已加）。
        var hostRefreshBtn = $id('sgHostRefresh');
        if (hostRefreshBtn) { sgBind(hostRefreshBtn, '刷新域名请求计数…', refreshStatus); }
        if ($id('sgHosts')) { refreshStatus(); }
        setInterval(function () {
            if (document.hidden) { return; }
            refreshStatus();
        }, 20000);

        // ─────────────── 媒体库：一处模型，两处视图 ───────────────
        // sgScope = 服务端已保存的媒体库范围（空数组 = 全部库）。
        // 首页那份下拉（.sg-lib）和「媒体库设置」页表格（.sg-lib2）都只是它的视图，
        // 任何一边改动都写回 sgScope 并立刻 POST，避免两处不一致。
        var sgLibraries = [];
        var sgScope = [];
        var scopeTimer = null;

        function libHint(text, quiet) {
            var node = $id('sgLibHint');
            if (node) { node.textContent = text || ''; }
            // quiet：只是「当前状态摘要」这类自动刷新，不当成用户动作的结果去弹气泡
            if (!quiet && !sgQuiet && text) { sgToast(text, sgTone(text)); }
        }

        function libTarget(label) {
            var node = $id('sgLibTarget');
            if (node) { node.textContent = label || ''; }
        }

        function boxEls() {
            return $$('.sg-lib').concat($$('.sg-lib2'));
        }

        function applyModelToChecks() {
            var set = {};
            (sgScope || []).forEach(function (s) { set[s] = true; });
            var all = !sgScope || sgScope.length === 0;
            boxEls().forEach(function (b) {
                var id = b.getAttribute('data-id');
                b.checked = all || !!set[id];
            });
            updatePickerSummary();
        }

        function setAllChecks(checked) {
            boxEls().forEach(function (b) { b.checked = checked; });
        }

        function readCheckedIds() {
            var ids = [];
            var seen = {};
            boxEls().forEach(function (b) {
                if (!b.checked) { return; }
                var id = b.getAttribute('data-id');
                if (id && !seen[id]) { seen[id] = true; ids.push(id); }
            });
            return ids;
        }

        // 勾选 → 模型：全勾 / 全不勾 都归一到「全部库」（空串），这样以后新增的库自动纳入
        function commitScope() {
            var total = sgLibraries.length;
            var ids = readCheckedIds();
            var emptied = (total > 0 && ids.length === 0);

            // 0.1.30 修：不再拦「取消最后一个库」。
            // 空范围在服务端等于「全部库」，所以取消到 0 个就等于全选 —— 行为照旧，但允许点，
            // 只把结果说清楚，别让勾选框「点了没反应」。
            var normalized = (total === 0 || ids.length === 0 || ids.length === total) ? [] : ids;
            sgScope = normalized;
            applyModelToChecks();
            renderLibTargetLine();

            if (emptied) {
                libHint('已取消全部勾选：空范围在服务端等于「全部库」，所以已恢复为全部库。');
            }

            if (scopeTimer) { clearTimeout(scopeTimer); }
            scopeTimer = setTimeout(function () {
                scopeTimer = null;
                saveScope(true);
            }, 400);
        }

        // 0.1.29：「仅电影 / 仅剧集」——按库类型一键收窄媒体库范围。
        // 不是筛显示，而是真的改写勾选并立即保存，跟手点勾选框同一个结果。
        function pickByType(type) {
            if (!sgLibraries.length) {
                libHint('还没读到媒体库，先点「重新读取」');
                return;
            }
            var ids = [];
            sgLibraries.forEach(function (lib) {
                if ((lib.type || '').toLowerCase() === type) { ids.push(lib.id); }
            });
            if (!ids.length) {
                libHint('这台 Emby 上没有「' + typeText(type) + '」类型的库');
                return;
            }
            libHint('正在改成「仅' + typeText(type) + '」…');
            // 若这一类型刚好等于全部库，就归一成「全部库」（空范围），跟手动全勾一致
            sgScope = (ids.length === sgLibraries.length) ? [] : ids;
            applyModelToChecks();
            renderLibTargetLine();
            saveScope(true).then(function () {
                libHint('已只选「' + typeText(type) + '」：' + ids.length + ' 个库（已保存）');
            });
        }

        function saveScope(silent) {
            var payload = (sgScope || []).join(';');
            if (!silent) { libHint('保存范围…'); }
            return serverPost('StrmGuard/Libraries/Scope', { Ids: payload }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                if (!silent) { libHint((d && d.message) || '已保存'); }
                else { libHint('媒体库范围已自动保存：' + ((d && d.message) || 'ok'), true); }
                if (d && d.scope) { sgScope = d.scope; applyModelToChecks(); renderLibTargetLine(); }
            }, function () {
                libHint('保存范围失败（需要管理员登录）');
            });
        }

        function scopeNames(scope) {
            var set = {};
            (scope || []).forEach(function (s) { set[s] = true; });
            return sgLibraries
                .filter(function (l) { return set[l.id]; })
                .map(function (l) { return l.name; });
        }

        function renderLibTargetLine() {
            var names = scopeNames(sgScope);
            libTarget(sgScope.length === 0
                ? '媒体库范围：全部 ' + sgLibraries.length + ' 个库（含以后新增的，只读库会被跳过）'
                : '媒体库范围：' + names.length + ' 个库 —— ' + names.join('、'));
        }

        function onOff(v, onText, offText) {
            return v ? '<span class="sg-on">' + (onText || '开') + '</span>'
                     : '<span class="sg-off">' + (offText || '关') + '</span>';
        }

        // 媒体库当前状态表（第四页）：勾选列 + 可写标识 + 关键设置
        // 0.1.29：库类型显示成人话。Emby 内部叫 movies / tvshows，界面上不该让用户猜。
        function typeText(t) {
            switch ((t || '').toLowerCase()) {
                case 'movies': return '电影';
                case 'tvshows': return '剧集';
                case 'music': return '音乐';
                case 'books': return '图书';
                case 'musicvideos': return '音乐视频';
                case 'homevideos': return '家庭视频';
                case 'boxsets': return '合集';
                case 'mixed': return '混合';
                default: return t || '-';
            }
        }

        function renderLibTable() {
            var tbody = $id('sgLibRows');
            if (!tbody) { return; }
            tbody.innerHTML = sgClean('');
            if (!sgLibraries.length) {
                tbody.innerHTML = sgClean('<tr><td colspan="10">没有读到媒体库</td></tr>');
                return;
            }
            var set = {};
            (sgScope || []).forEach(function (s) { set[s] = true; });
            var all = sgScope.length === 0;

            sgLibraries.forEach(function (lib) {
                var tr = document.createElement('tr');
                var langs = lib.subtitleLanguages ? lib.subtitleLanguages : '（空）';
                // 只读库要一眼看得出来：批量更新会跳过它们
                var wr = lib.writable
                    ? '<span class="sg-badge">可写</span>'
                    : '<span class="sg-badge warn">只读</span>';
                tr.innerHTML = sgClean('<td class="sg-ck"><input type="checkbox" class="sg-lib2" /></td>' +
                    '<td>' + (lib.name || '') + '</td>' +
                    '<td>' + typeText(lib.type) + '</td>' +
                    '<td>' + wr + '</td>' +
                    '<td style="max-width:320px;word-break:break-all">' + ((lib.paths || []).join('<br/>') || '-') + '</td>' +
                    '<td>' + onOff(lib.realtime) + '</td>' +
                    '<td>' + onOff(lib.tmdb) + '</td>' +
                    '<td>' + onOff(lib.saveLocalMetadata) + '</td>' +
                    '<td>' + onOff(lib.multiVersionByMetadata) + '</td>' +
                    '<td>' + langs + '</td>');
                var box = tr.querySelector('.sg-lib2');
                if (box) {
                    box.setAttribute('data-id', lib.id || '');
                    box.setAttribute('data-name', lib.name || '');
                    box.checked = all || !!set[lib.id];
                }
                tbody.appendChild(tr);
            });
        }

        // ── 媒体库范围：多选下拉（首页） ──
        function updatePickerSummary() {
            var boxes = $$('.sg-lib');
            var picked = boxes.filter(function (b) { return b.checked; });
            var text = $id('sgLibPickerText');
            var count = $id('sgLibCount');
            var label;
            if (!boxes.length || !picked.length || picked.length === boxes.length) {
                label = '全部媒体库（未限制）';
            } else {
                var names = picked.map(function (b) { return b.getAttribute('data-name') || b.getAttribute('data-id'); });
                label = '已选 ' + picked.length + '/' + boxes.length + ' 个：' + names.slice(0, 3).join('、') + (names.length > 3 ? ' 等' : '');
            }
            if (text) { text.textContent = label; }
            if (count) { count.textContent = boxes.length ? (picked.length + '/' + boxes.length + ' 已选') : ''; }
        }

        // 0.1.29：泛化成「按钮 id 必须叫 <容器id>Btn、面板叫 <容器id>Panel」。
        // 以前这里写死两个 id，且按钮上的 data-ms-toggle 漏了值 —— 结果字幕语言那个下拉永远打不开。
        function togglePicker(id, open) {
            if (!id) { return; }
            var box = $id(id);
            var panel = $id(id + 'Panel');
            if (!panel) { return; }
            var next = (typeof open === 'boolean') ? open : panel.hidden;
            panel.hidden = !next;
            if (box) { box.classList.toggle('open', next); }
            var btn = $id(id + 'Btn');
            if (btn) { btn.setAttribute('aria-expanded', next ? 'true' : 'false'); }
        }

        function renderPicker() {
            var list = $id('sgLibList');
            if (!list) { return; }
            list.innerHTML = sgClean('');
            if (!sgLibraries.length) {
                list.innerHTML = sgClean('<div class="sg-ms-empty">没有读到媒体库</div>');
                updatePickerSummary();
                return;
            }
            var set = {};
            (sgScope || []).forEach(function (s) { set[s] = true; });
            var all = sgScope.length === 0;

            sgLibraries.forEach(function (lib) {
                var item = document.createElement('label');
                item.className = 'sg-ms-item';

                var box = document.createElement('input');
                box.type = 'checkbox';
                box.className = 'sg-lib';
                box.setAttribute('data-id', lib.id || '');
                box.setAttribute('data-name', lib.name || '');
                box.setAttribute('data-writable', lib.writable ? '1' : '0');
                box.checked = all || !!set[lib.id];

                var name = document.createElement('span');
                name.className = 'sg-ms-name';
                name.textContent = lib.name || ('库 ' + lib.id);

                var type = document.createElement('em');
                type.textContent = typeText(lib.type) + (lib.writable ? '' : ' · 只读');

                item.appendChild(box);
                item.appendChild(name);
                item.appendChild(type);
                list.appendChild(item);
            });
            updatePickerSummary();
        }

        // ── 字幕语言：多选下拉（第三页） ──
        var SUB_LANGS = [
            ['chi', '中文'], ['eng', '英语'], ['jpn', '日语'], ['kor', '韩语'],
            ['fre', '法语'], ['ger', '德语'], ['spa', '西班牙语'], ['rus', '俄语'],
            ['por', '葡萄牙语'], ['ita', '意大利语'], ['tha', '泰语'], ['vie', '越南语']
        ];

        function renderSubPicker() {
            var list = $id('sgSubList');
            if (!list) { return; }
            list.innerHTML = sgClean('');
            SUB_LANGS.forEach(function (pair) {
                var item = document.createElement('label');
                item.className = 'sg-ms-item';

                var box = document.createElement('input');
                box.type = 'checkbox';
                box.className = 'sg-sublang';
                box.setAttribute('data-code', pair[0]);

                var name = document.createElement('span');
                name.className = 'sg-ms-name';
                name.textContent = pair[1] + '（' + pair[0] + '）';

                item.appendChild(box);
                item.appendChild(name);
                list.appendChild(item);
            });
            updateSubSummary();
        }

        function updateSubSummary() {
            var boxes = $$('.sg-sublang');
            var picked = boxes.filter(function (b) { return b.checked; });
            var text = $id('sgSubPickerText');
            var count = $id('sgSubCount');
            if (text) {
                text.textContent = picked.length
                    ? '已选 ' + picked.length + ' 种：' + picked.map(function (b) { return b.getAttribute('data-code'); }).join(',')
                    : '不改（保持库当前设置）';
            }
            if (count) { count.textContent = picked.length ? (picked.length + ' 已选') : ''; }
        }

        function pickedSubLanguages() {
            return $$('.sg-sublang')
                .filter(function (b) { return b.checked; })
                .map(function (b) { return b.getAttribute('data-code'); })
                .join(',');
        }

        // ── 插件任务的字幕语言（OpenSubtitles 两字母码，多选下拉）──
        var PLUGIN_SUB_LANGS = [
            ['zh-cn', '简体中文'], ['zh-tw', '繁体中文（台湾）'], ['zh-hk', '繁体中文（香港）'],
            ['en', '英语'], ['ja', '日语'], ['ko', '韩语'], ['fr', '法语'], ['de', '德语'],
            ['es', '西班牙语'], ['ru', '俄语'], ['pt', '葡萄牙语'], ['it', '意大利语'],
            ['th', '泰语'], ['vi', '越南语'], ['ar', '阿拉伯语']
        ];

        function renderPluginSubLang() {
            var list = $id('sgMsSubLangList');
            if (!list) { return; }
            list.innerHTML = sgClean('');
            PLUGIN_SUB_LANGS.forEach(function (pair) {
                var item = document.createElement('label');
                item.className = 'sg-ms-item';

                var box = document.createElement('input');
                box.type = 'checkbox';
                box.className = 'sg-psub';
                box.setAttribute('data-code', pair[0]);

                var name = document.createElement('span');
                name.className = 'sg-ms-name';
                name.textContent = pair[1] + '（' + pair[0] + '）';

                item.appendChild(box);
                item.appendChild(name);
                list.appendChild(item);
            });
        }

        function pickedPluginSub() {
            return $$('.sg-psub')
                .filter(function (b) { return b.checked; })
                .map(function (b) { return b.getAttribute('data-code'); });
        }

        function commitPluginSubLang() {
            var picked = pickedPluginSub();
            var hidden = $id('SubtitleLanguages');
            if (hidden) { hidden.value = picked.join(','); }

            var text = $id('sgMsSubLangText');
            if (text) {
                text.textContent = picked.length ? picked.join(' › ') : '未选择（默认 zh-cn › zh-tw › en）';
            }
            var count = $id('sgMsSubLangCount');
            if (count) { count.textContent = picked.length ? (picked.length + ' 已选') : ''; }
        }

        function pullPluginSubLang() {
            var hidden = $id('SubtitleLanguages');
            var raw = hidden && hidden.value ? hidden.value : '';
            var set = {};
            raw.split(',').forEach(function (v) {
                v = (v || '').trim().toLowerCase();
                if (v) { set[v] = true; }
            });
            $$('.sg-psub').forEach(function (b) { b.checked = !!set[b.getAttribute('data-code')]; });
            commitPluginSubLang();
        }

        function loadLibraries() {
            var list = $id('sgLibList');
            if (list) { list.innerHTML = sgClean('<div class="sg-ms-empty">读取中…</div>'); }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Libraries')).then(function (d) {
                sgLibraries = d.libraries || [];
                sgScope = d.scope || [];
                renderPicker();
                renderLibTable();
                renderLibTargetLine();
                applyModelToChecks();

                var writable = sgLibraries.filter(function (l) { return l.writable; }).length;
                libHint((d.scopeMode === 'all' ? '当前：全部媒体库（未设范围）' : '当前：已选 ' + sgScope.length + ' 个库') +
                    '｜可写库 ' + writable + '/' + sgLibraries.length +
                    (writable < sgLibraries.length ? '（灰掉的库在当前 Emby 上不支持批量写入）' : ''), true);
                if (!sgQuiet) {
                    sgToast('媒体库已刷新：共 ' + sgLibraries.length + ' 个，可写 ' + writable + ' 个',
                        writable ? 'ok' : 'warn');
                }
            }, function () {
                if (list) { list.innerHTML = sgClean('<div class="sg-ms-empty">读取失败（需要管理员登录）</div>'); }
                var tbody = $id('sgLibRows');
                if (tbody) { tbody.innerHTML = sgClean('<tr><td colspan="10">读取失败（需要管理员登录）</td></tr>'); }
                libTarget('');
                sgToast('读取媒体库失败（需要管理员登录）', 'err');
            });
        }

        function triValue(id) {
            var input = $id(id);
            if (!input || input.value === '') { return null; }
            return input.value === 'true';
        }

        // 写入过程/结果只有一个出口：下面这张「库名 / 写入结果」表。
        // 以前上面还有一条 sgLibResult 文案，接口返回「没有要改的项」时只更新那条，
        // 表格一直停在「还没有执行过批量更新」，看起来像没点成功。
        function renderApplyPending(names) {
            var tbody = $id('sgApplyRows');
            if (!tbody) { return; }
            var label = (names && names.length) ? names.join('、') : '全部库（只读库自动跳过）';
            tbody.innerHTML = sgClean('<tr><td colspan="2">写入中…（对象：' + label + '）</td></tr>');
        }

        function renderApplyRows(d) {
            var tbody = $id('sgApplyRows');
            if (!tbody) { return; }
            tbody.innerHTML = sgClean('');

            if (d && d.ok === false) {
                tbody.innerHTML = sgClean('<tr><td colspan="2"><span style="color:#e0a37b">' +
                    (d.message || '没有写入任何项') + '</span></td></tr>');
                return;
            }

            var changes = (d && d.changed) || [];
            var errors = (d && d.errors) || [];
            var names = (d && d.targets) || [];

            if (!names.length && !changes.length && !errors.length) {
                tbody.innerHTML = sgClean('<tr><td colspan="2">没有可显示的结果</td></tr>');
                return;
            }

            names.forEach(function (name) {
                var hit = null;
                changes.forEach(function (c) { if (!hit && c.indexOf(name + '：') === 0) { hit = c.substring(name.length + 1); } });
                var bad = null;
                errors.forEach(function (e) { if (!bad && e.indexOf(name + '：') === 0) { bad = e.substring(name.length + 1); } });

                var tr = document.createElement('tr');
                tr.innerHTML = sgClean('<td>' + name + '</td><td>' +
                    (bad ? '<span style="color:#e06b6b">失败：' + bad + '</span>'
                         : hit ? '<span class="sg-on">' + hit + '</span>'
                               : '<span class="sg-off">本来就是所选值，无需改动</span>') + '</td>');
                tbody.appendChild(tr);
            });

            // 没落到 targets 里的错误（例如整个库找不到）也补一行
            errors.forEach(function (e) {
                var shown = names.some(function (n) { return e.indexOf(n + '：') === 0; });
                if (shown) { return; }
                var tr = document.createElement('tr');
                tr.innerHTML = sgClean('<td>-</td><td><span style="color:#e06b6b">' + e + '</span></td>');
                tbody.appendChild(tr);
            });
        }

        function applyLibraryOptions() {
            if (!sgConfirm('会把勾选的选项批量写进媒体库设置（实时监控 / TMDB / 多版本），确定？', 'lib:apply')) { return; }
            // 作用对象 = 已保存的媒体库范围（服务端也只按范围处理，传 Ids 也不看）
            var body = {
                RealtimeMonitor: triValue('sgLibRealtime'),
                EnableTmdb: triValue('sgLibTmdb'),
                MultiVersionByMetadata: triValue('sgLibMultiVersion'),
                SaveLocalMetadata: triValue('sgLibSaveLocal'),
                SubtitleLanguages: pickedSubLanguages(),
                PreferredMetadataLanguage: (function () {
                    var s = $id('sgLibMetaLang');
                    return s ? (s.value || '') : '';
                })()
            };

            var names = scopeNames(sgScope);
            renderApplyPending(names);

            // 先确保勾选已落盘，再写库设置——避免「刚勾完就点更新，服务端还用旧范围」
            saveScope(true).then(function () {
                return serverPost('StrmGuard/Libraries/Apply', body);
            }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                renderApplyRows(d);
                sgToast((d && d.message) || ('已写入 ' + names.length + ' 个库的库设置'), (d && d.ok === false) ? 'err' : 'ok');
                loadLibraries();
            }, function () {
                renderApplyRows({ ok: false, message: '写入失败：接口没返回（查看 Emby 日志）' });
                sgToast('写入库设置失败：接口没返回', 'err');
            });
        }

        // ─────────────── 版本信息 ───────────────

        function setVerLatest(text, color) {
            var node = $id('sgVerLatest');
            if (!node) { return; }
            node.textContent = text;
            node.style.color = color || '';
        }

        function loadVersion(checkRemote) {
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Version?Local=' + (checkRemote ? 'false' : 'true'))).then(function (d) {
                var v = $id('sgVerVersion');
                if (v) { v.textContent = 'v' + (d.version || '?'); }
                var repo = $id('sgVerRepo');
                if (repo && d.repo) { repo.textContent = d.repo; repo.setAttribute('href', d.repo); }
                if (!checkRemote) { return; }

                var out = $id('sgVerResult');
                if (d.latest) { setVerLatest('v' + d.latest, d.hasUpdate ? '#e0a37b' : '#5fbf7f'); }
                if (out) {
                    out.textContent = (d.message || '') +
                        (d.checkedAt ? '（检查于 ' + d.checkedAt + (d.proxied ? '，经代理' : '，直连') + '）' : '');
                    out.style.color = d.hasUpdate ? '#e0a37b' : (d.ok ? '#5fbf7f' : '');
                }
                sgToast(d.hasUpdate ? ('发现新版本 v' + d.latest + '（当前 v' + (d.version || '?') + '）') :
                    (d.message || '版本检查完成'), d.hasUpdate ? 'warn' : (d.ok ? 'ok' : 'err'));
            }, function () {
                var out = $id('sgVerResult');
                if (out) { out.textContent = '版本接口不可用'; }
                sgToast('版本检查失败：StrmGuard/Version 接口不可用', 'err');
            });
        }

        // ─────────────── 出站代理测试 ───────────────

        // 0.1.29：地址规范化（前端先做一遍，避免用户漏 http:// 时看着像「代理坏了」）。
        // 真正的规范化在后端 OutboundProxy.Normalize，这里只是让输入框里的值先变得像样。
        function normalizeProxyInput(raw) {
            var v = (raw || '').replace(/^[\s"'“”]+|[\s"'“”]+$/g, '');
            if (!v) { return ''; }
            if (/^socks/i.test(v)) { return v; }          // socks 交给后端提示「只支持 HTTP」
            if (!/^https?:\/\//i.test(v)) { v = 'http://' + v.replace(/^\/+/, ''); }
            return v;
        }

        function testProxy(direct, presetUrl) {
            var urlInput = $id('OutboundProxyUrl');
            var proxyUrl = (typeof presetUrl === 'string')
                ? presetUrl
                : (urlInput ? (urlInput.value || '').trim() : '');
            var out = $id('sgProxyResult');
            var btn = $id(direct ? 'sgProxyTestDirect' : 'sgProxyTest');
            if (btn) { btn.disabled = true; }
            if (out) {
                out.textContent = direct ? '测试中…（强制直连，不经代理）' : '测试中…（按当前代理地址请求 api.themoviedb.org）';
                out.style.color = '';
            }

            serverPost('StrmGuard/Proxy/Test', {
                Url: 'https://api.themoviedb.org/3/configuration',
                // 用输入框里的值，未保存也能先测；direct = 绕过代理对照一次
                ProxyUrl: direct ? 'direct' : proxyUrl
            }).then(function (r) {
                var d = r;
                if (typeof r === 'string') {
                    try { d = r ? JSON.parse(r) : null; } catch (e) { d = { message: r }; }
                }
                if (out) {
                    var ok = !!(d && d.available);
                    var ms = (d && d.elapsedMs) ? d.elapsedMs : 0;
                    var head = ok ? '可用' : '不可用';
                    var tail = [];
                    if (d && d.status) { tail.push('HTTP ' + d.status); }
                    if (d && d.proxied) {
                        tail.push('经代理 ' + (d.proxyUrl || proxyUrl || ''));
                    } else if (direct) {
                        tail.push('直连（不用代理）');
                    } else {
                        tail.push('没走代理');
                    }
                    if (d && d.message) { tail.push(d.message); }
                    else if (!ok) {
                        var raw = '';
                        try { raw = JSON.stringify(d); } catch (e0) { raw = String(d); }
                        tail.push('后端没给原因，原始返回 ' + ((raw || '空').substring(0, 160)));
                    }
                    // 第 1 行：结论 + 延迟；第 2 行：这条延迟是走代理还是直连；
                    // 第 3 行（失败时）：排查建议；第 4 行：内置元数据获取器覆盖数
                    var viaProxy = !!(d && d.proxied);
                    var isTimeout = false;
                    if (!ok) {
                        var msgLow = String((d && d.message) || '').toLowerCase();
                        isTimeout = /超时|timeout|timed out/.test(msgLow) || ms >= 8000;
                    }
                    // 0.1.31：成功走正绿、失败走红，延迟数字单独加粗。
                    var msTxt = '<b>' + (Number(ms) || 0) + '</b> ms';
                    var line2 = (viaProxy ? '代理 + ' : '直连 + ') + 'api.themoviedb.org/3/configuration 延迟 ' +
                                msTxt + (isTimeout ? ' 超时' : '');
                    var lines = [head + '，延迟 ' + msTxt, line2];
                    if (!ok) { lines.push('建议检查局域网代理服务是否正常，或检查代理地址是否正确'); }
                    out.classList.add('sg-proxy-out');
                    out.classList.remove('ok');
                    out.classList.remove('bad');
                    out.classList.add(ok ? 'ok' : 'bad');
                    out.style.color = '';
                    out.innerHTML = lines.join('<br>');
                    sgToast(head + '，延迟 ' + (Number(ms) || 0) + ' ms（' +
                        (viaProxy ? '经代理' : (direct ? '强制直连' : '没走代理')) + '）', ok ? 'ok' : 'err');
                }
                if (btn) { btn.disabled = false; }
            }, function () {
                if (out) {
                    out.classList.add('sg-proxy-out', 'bad');
                    out.textContent = '不可用：请求没发出去（查看 Emby 日志）';
                    out.style.color = '';
                }
                sgToast('代理测试不可用：请求没发出去', 'err');
                if (btn) { btn.disabled = false; }
            });
        }

        // 0.1.29：「应用」= 保存地址 → 接管 Emby 内置元数据获取器 → 顺手验证一次链路。
        // 以前这儿叫「测试」，测完什么也没存，用户得自己再去点保存，容易以为「测通了却没生效」。
        function applyProxy() {
            var urlInput = $id('OutboundProxyUrl');
            var out = $id('sgProxyResult');
            var btn = $id('sgProxyTest');
            var url = normalizeProxyInput(urlInput ? urlInput.value : '');
            if (urlInput) { urlInput.value = url; }

            if (btn) { btn.disabled = true; }
            if (out) {
                out.textContent = '正在保存并应用到内置元数据获取器…';
                out.style.color = '';
            }

            // save() 内部：写回插件配置 → 立刻 applyProviderProxy() 打补丁 → 刷新库列表
            save(true).then(function () {
                if (out) {
                    out.textContent = '已保存，正在验证链路…';
                    out.style.color = '';
                }
                loadProviderProxyState();
                testProxy(false, url);
                setTimeout(function () { if (btn) { btn.disabled = false; } }, 300);
            }, function () {
                if (out) {
                    out.textContent = '应用失败：配置没保存上（查看 Emby 日志）';
                    out.style.color = '#e06b6b';
                }
                if (btn) { btn.disabled = false; }
            });
        }

        // ─────────────── 内置元数据获取器代理覆盖（0.1.21，只让刮削站域名借道） ───────────────
        // 插件只给自己发请求走代理是不够的：Emby 内置的 TheMovieDb 元数据获取器有自己的 IHttpClient。
        // 这里把它的 HttpClient 字段换成一个「公网走代理、内网直连」的装饰器，原生刮削才会真正复活。

        function renderProviderProxy(d) {
            var state = $id('sgProxyProviderState');
            var out = $id('sgProxyProviderResult');
            var patch = (d && d.patch) || {};
            var patched = patch.patched || 0;

            if (state) {
                state.setAttribute('data-patched', String(patched || 0));
                if (patched > 0) {
                    state.textContent = '已覆盖 ' + patched + ' 个内置元数据获取器';
                    state.style.color = '#5fbf7f';
                } else if (patch.enabled) {
                    state.textContent = '尚未覆盖（点左侧按钮应用）';
                    state.style.color = '#e0a37b';
                } else {
                    state.textContent = '代理未启用，内置元数据获取器直连';
                    state.style.color = '';
                }
            }

            if (out && patch.message) {
                out.textContent = patch.message;
                out.style.color = patched > 0 ? '#5fbf7f' : '';
                if (!sgQuiet) {
                    // 用户要的就是这一句（服务端返回文本的最后一行）：已覆盖 N 个内置元数据获取器
                    sgToast(patched > 0 ? ('已覆盖 ' + patched + ' 个内置元数据获取器') : patch.message,
                        patched > 0 ? 'ok' : 'warn');
                }
            }
        }

        function loadProviderProxyState() {
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Proxy/Providers')).then(function (d) {
                renderProviderProxy(d);
            }, function () {
                var state = $id('sgProxyProviderState');
                if (state) { state.textContent = '状态接口不可用'; }
            });
        }

        function applyProviderProxy(silent) {
            var btn = $id('sgProxyApplyProviders');
            var out = $id('sgProxyProviderResult');
            if (btn) { btn.disabled = true; }
            if (out && !silent) {
                out.textContent = '正在给内置元数据获取器套代理…';
                out.style.color = '';
            }

            serverPost('StrmGuard/Proxy/Providers/Apply', {}).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                renderProviderProxy(d);
                if (out && !(d && d.patch && d.patch.message)) {
                    out.textContent = d && d.ok ? '已应用到内置元数据获取器' : '没有找到可覆盖的元数据获取器（查看 Emby 日志）';
                    out.style.color = d && d.ok ? '#5fbf7f' : '#e0a37b';
                }
                if (btn) { btn.disabled = false; }
            }, function () {
                if (out) {
                    out.textContent = '应用失败：请求没发出去（查看 Emby 日志）';
                    out.style.color = '#e06b6b';
                }
                if (btn) { btn.disabled = false; }
            });
        }

        function testOpenSubtitles() {
            var btn = $id('sgOpenSubTest');
            var out = $id('sgOpenSubResult');
            var keyInput = $id('OpenSubtitlesApiKey');
            var key = keyInput ? (keyInput.value || '').trim() : '';
            if (btn) { btn.disabled = true; }
            if (out) {
                out.textContent = '测试中…（会经出站代理访问 api.opensubtitles.com）';
                out.style.color = '';
            }
            // 前端传当前输入框的值，所以「刚改完还没保存」也能先测
            serverPost('StrmGuard/OpenSub/Test', { ApiKey: key }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                if (out) {
                    out.textContent = (d && d.message) || '没有返回信息';
                    out.style.color = d && d.available ? '#5fbf7f' : '#e06b6b';
                }
                sgToast((d && d.message) || '没有返回信息', d && d.available ? 'ok' : 'err');
                if (btn) { btn.disabled = false; }
            }, function () {
                if (out) {
                    out.classList.add('sg-proxy-out', 'bad');
                    out.textContent = '不可用：请求没发出去（查看 Emby 日志）';
                    out.style.color = '';
                }
                sgToast('OpenSubtitles 测试失败：请求没发出去', 'err');
                if (btn) { btn.disabled = false; }
            });
        }

        // ─────────────── API Key 账号池（0.1.19） ───────────────
        // 设计：折叠块里先放「是否启用」，勾上才显示备用 key 输入框和测试按钮。
        // 主 key 仍用上面各自的原输入框，备用 key 单独一个 textarea（一行一个）。
        var POOL_SOURCES = {
            tmdb: { flag: 'TmdbKeyPoolEnabled', key: 'TmdbApiKey', extras: 'TmdbApiKeys', body: 'sgPoolBody-tmdb', out: 'sgPoolRes-tmdb' },
            opensubtitles: { flag: 'OpenSubtitlesKeyPoolEnabled', key: 'OpenSubtitlesApiKey', extras: 'OpenSubtitlesApiKeys', body: 'sgPoolBody-opensubtitles', out: 'sgPoolRes-opensubtitles' },
            fanart: { flag: 'FanartKeyPoolEnabled', key: 'FanartApiKey', extras: 'FanartApiKeys', body: 'sgPoolBody-fanart', out: 'sgPoolRes-fanart' },
            omdb: { flag: 'OmdbKeyPoolEnabled', key: 'OmdbApiKey', extras: 'OmdbApiKeys', body: 'sgPoolBody-omdb', out: 'sgPoolRes-omdb' },
            // 豆瓣没有 API Key：这里「池」指访问身份（多 UA / 多 Cookie），只是复用同一套「勾了才展开」
            douban: { flag: 'DoubanIdentityPoolEnabled', key: 'DoubanCookies', extras: null, body: 'sgPoolBody-douban', out: '' }
        };

        function poolCfg(src) {
            var c = POOL_SOURCES[src];
            if (!c) { return null; }
            var flag = $id(c.flag);
            return flag && flag.checked ? c : null;
        }

        // 勾上「启用账号池轮询」才展开备用 key 区域
        function syncPools() {
            Object.keys(POOL_SOURCES).forEach(function (src) {
                var c = POOL_SOURCES[src];
                var body = $id(c.body);
                if (body) { body.hidden = !poolCfg(src); }
            });
        }

        function poolEscape(text) {
            return String(text == null ? '' : text)
                .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
        }

        function poolRes(src, html) {
            var c = POOL_SOURCES[src];
            var out = c ? $id(c.out) : null;
            if (out) { out.innerHTML = sgClean(html); }
        }

        // 逐把测：把页面上「没保存」的主 key + 备用 key 一起传，后端一把一把打最轻的请求
        function testPool(src) {
            var c = poolCfg(src);
            if (!c) { poolRes(src, '先勾上「启用账号池轮询」再测。'); return; }
            var keyInput = $id(c.key);
            var extrasInput = $id(c.extras);
            var btn = document.querySelector('[data-pooltest="' + src + '"]');
            if (btn) { btn.disabled = true; }
            poolRes(src, '测试中…（会按设置走局域网出站代理，每把 key 打一次）');

            serverPost('StrmGuard/KeyPool/Test', {
                Source: src,
                Primary: keyInput ? keyInput.value : '',
                Extras: extrasInput ? extrasInput.value : '',
                Enabled: true
            }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                if (!d || !d.results) {
                    poolRes(src, poolEscape((d && d.message) || '没有返回信息'));
                    if (btn) { btn.disabled = false; }
                    return;
                }

                var lines = ['<b>' + poolEscape(d.message) + '</b>'];
                d.results.forEach(function (k) {
                    var cls = k.ok ? 'k-ok' : 'k-bad';
                    lines.push('<span class="' + cls + '">' + (k.ok ? '✓' : '✗') + ' #' + (k.index + 1) +
                        (k.primary ? '（主）' : '') + ' ' + poolEscape(k.masked) + '</span> ' +
                        poolEscape(k.message) + (k.status ? ' [HTTP ' + k.status + ']' : ''));
                });
                poolRes(src, lines.join('<br />'));
                var bad = 0;
                d.results.forEach(function (k) { if (!k.ok) { bad++; } });
                sgToast(d.message + (bad ? ('（' + bad + ' 把不可用）') : ''), bad ? 'warn' : 'ok');
                if (btn) { btn.disabled = false; }
            }, function () {
                poolRes(src, '测试失败：请求没发出去（查看 Emby 日志）');
                sgToast('Key 测试失败：请求没发出去', 'err');
                if (btn) { btn.disabled = false; }
            });
        }

        // 看状态：读服务端内存里的轮询指针 + 每把 key 的用量/冷却
        function showPoolStatus(src) {
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/KeyPool')).then(function (d) {
                var list = (d && d.sources) || [];
                var hit = null;
                list.forEach(function (s) { if (s.source === src) { hit = s; } });
                if (!hit) { poolRes(src, '没读到这个源的状态'); return; }
                if (!hit.keys || hit.keys.length === 0) {
                    poolRes(src, '还没有 key（主 key 和备用都空）。');
                    return;
                }

                var lines = ['共 <b>' + hit.count + '</b> 把，当前可用 <b>' + hit.ready + '</b> 把｜启用账号池：' + (hit.enabled ? '是' : '否')];
                hit.keys.forEach(function (k) {
                    var cls = k.state === 'cooldown' ? 'k-cool' : (k.uses > 0 ? 'k-ok' : '');
                    var extra = k.state === 'cooldown'
                        ? '冷却中，剩 ' + k.cooldownRemainingSeconds + ' 秒'
                        : (k.uses > 0 ? '正常' : '还没用过');
                    lines.push('<span class="' + cls + '">#' + (k.index + 1) + (k.primary ? '（主）' : '') +
                        ' ' + poolEscape(k.masked) + '</span> 用过 ' + k.uses + ' 次｜失败 ' + k.failures +
                        ' 次｜' + extra + (k.lastError ? '｜' + poolEscape(k.lastError) : ''));
                });
                poolRes(src, lines.join('<br />'));
                sgToast('共 ' + hit.count + ' 把 Key，当前可用 ' + hit.ready + ' 把', hit.ready > 0 ? 'ok' : 'warn');
            }, function () {
                poolRes(src, '状态接口不可用');
                sgToast('Key 状态读取失败：接口不可用', 'err');
            });
        }

        function bindPools() {
            Object.keys(POOL_SOURCES).forEach(function (src) {
                var c = POOL_SOURCES[src];
                var flag = $id(c.flag);
                if (flag) { flag.onchange = syncPools; }
                var testBtn = document.querySelector('[data-pooltest="' + src + '"]');
                if (testBtn) { sgBind(testBtn, '逐把测试这一组 Key…', function () { testPool(src); }); }
                var statusBtn = document.querySelector('[data-poolstatus="' + src + '"]');
                if (statusBtn) { sgBind(statusBtn, '读取这一组 Key 的使用状态…', function () { showPoolStatus(src); }); }
            });
            syncPools();
        }

        // ─────────────── 元数据获取器排序（拖动） ───────────────
        // 服务端 GET /StrmGuard/Fetchers?Type=Movie|Series 返回样本库里已启用的元数据获取器 id 列表，
        // POST /StrmGuard/Fetchers/Order {Type,Order} 把顺序写到范围内所有同类库。
        var FETCHER_NAMES = {
            TheMovieDb: 'TMDb',
            TheMovieDbImages: 'TMDb 图片',
            NfoMetadata: 'NFO 元数据',
            NfoImageProvider: 'NFO 图片',
            Omdb: 'OMDb 评分',
            OmdbImageProvider: 'OMDb 图片',
            Fanart: 'Fanart.tv',
            FanartTv: 'Fanart.tv',
            FanartImageProvider: 'Fanart 图片',
            TmdbImageProvider: 'TMDb 图片',
            Tvdb: 'TVDB',
            TvdbV4: 'TVDB v4',
            TvdbImageProvider: 'TVDB 图片',
            OpenSubtitles: 'OpenSubtitles',
            SubDb: 'SubDB',
            Subscene: 'Subscene',
            EmbeddedImageExtractor: '视频内嵌图片',
            EmbeddedMetadataExtractor: '视频内嵌元数据',
            StudioImages: '制片厂图片',
            ScreenGrab: '自动截帧',
            MusicBrainz: 'MusicBrainz',
            AudioDb: 'AudioDB',
            Template: '模板'
        };

        function fetcherLabel(id) {
            return FETCHER_NAMES[id] || id;
        }

        function fetchBox(type) {
            return $id(type === 'Movie' ? 'sgFetchMovie' : 'sgFetchTv');
        }

        // 0.1.29：列表改成「这台机器上所有元数据获取器」，已启用的排在前面并勾上。
        // 以前只列已启用的，所以新装插件（豆瓣）点「重新读取」永远看不到 —— 它本来就不在启用列表里。
        function renderFetchers(type, ids, available) {
            var box = fetchBox(type);
            if (!box) { return; }
            box.innerHTML = sgClean('');

            var enabled = ids || [];
            var all = enabled.slice();
            (available || []).forEach(function (id) {
                if (all.indexOf(id) < 0) { all.push(id); }
            });

            if (!all.length) {
                box.innerHTML = sgClean('<div class="sg-fetch-empty">这台 Emby 没枚举到元数据获取器（可能还没装任何刮削插件）。</div>');
                return;
            }

            all.forEach(function (id) {
                var on = enabled.indexOf(id) >= 0;
                var item = document.createElement('div');
                item.className = 'sg-fetch-item' + (on ? '' : ' sg-fetch-off');
                item.setAttribute('data-id', id);
                item.setAttribute('data-on', on ? '1' : '0');
                item.setAttribute('title', on ? '拖动可调整优先级' : '未启用：勾上再保存就会写进库');
                item.innerHTML = sgClean('<input type="checkbox" class="sg-fetch-on"' + (on ? ' checked' : '') + ' />' +
                    '<span class="sg-fetch-idx">' + (on ? (enabled.indexOf(id) + 1) : '-') + '</span>' +
                    '<span class="sg-fetch-name">' + fetcherLabel(id) + '</span>' +
                    '<span class="sg-fetch-id">' + id + '</span>' +
                    '<span class="sg-grip">≡</span>');
                box.appendChild(item);
            });
            bindFetchDrag(box);
        }

        function refreshFetcherIdx(box) {
            var n = 0;
            Array.prototype.forEach.call(box.querySelectorAll('.sg-fetch-item'), function (it) {
                var idx = it.querySelector('.sg-fetch-idx');
                if (!idx) { return; }
                idx.textContent = it.getAttribute('data-on') === '1' ? String(++n) : '-';
            });
        }

        // 原生 HTML5 拖拽：不引第三方库，桌面端够用；手机端点上下箭头式的重排意义不大，这里只做拖动。
        function bindFetchDrag(box) {
            var dragging = null;

            function refreshIdx() {
                refreshFetcherIdx(box);
            }

            Array.prototype.forEach.call(box.querySelectorAll('.sg-fetch-item'), function (it) {
                it.setAttribute('draggable', 'true');

                it.addEventListener('dragstart', function (e) {
                    dragging = it;
                    it.classList.add('dragging');
                    try {
                        e.dataTransfer.effectAllowed = 'move';
                        e.dataTransfer.setData('text/plain', it.getAttribute('data-id') || '');
                    } catch (x) { }
                });

                it.addEventListener('dragend', function () {
                    it.classList.remove('dragging');
                    dragging = null;
                    refreshIdx();
                });

                it.addEventListener('dragover', function (e) {
                    if (!dragging || dragging === it) { return; }
                    e.preventDefault();
                    var rect = it.getBoundingClientRect();
                    var after = (e.clientY - rect.top) > rect.height / 2;
                    box.insertBefore(dragging, after ? it.nextSibling : it);
                });

                it.addEventListener('drop', function (e) { e.preventDefault(); });
            });
        }

        function readFetcherOrder(type) {
            var box = fetchBox(type);
            if (!box) { return []; }
            return Array.prototype.filter.call(box.querySelectorAll('.sg-fetch-item'), function (it) {
                var cb = it.querySelector('.sg-fetch-on');
                return !cb || cb.checked;
            }).map(function (it) {
                return it.getAttribute('data-id');
            });
        }

        function loadFetchers() {
            ['Movie', 'Series'].forEach(function (type) {
                var box = fetchBox(type);
                if (box) { box.innerHTML = sgClean('<div class="sg-fetch-empty">读取中…</div>'); }

                ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Fetchers?Type=' + type)).then(function (d) {
                    renderFetchers(type, d.fetchers || [], d.available || []);
                    var hint = $id(type === 'Movie' ? 'sgFetchMovieHint' : 'sgFetchTvHint');
                    if (hint) { hint.textContent = (d.message || '') + (d.type ? '（类型 ' + d.type + '）' : ''); }
                    if (!sgQuiet) {
                        sgToast('已读取' + (type === 'Movie' ? '电影' : '剧集') + '获取器 ' + (d.fetchers || []).length +
                            ' 个（可用 ' + (d.available || []).length + ' 个）', 'ok');
                    }
                }, function () {
                    var b = fetchBox(type);
                    if (b) { b.innerHTML = sgClean('<div class="sg-fetch-empty">读取失败（需要管理员登录）</div>'); }
                    sgToast('获取器读取失败（需要管理员登录）', 'err');
                });
            });
        }

        function saveFetcherOrder(type) {
            var order = readFetcherOrder(type);
            var hint = $id(type === 'Movie' ? 'sgFetchMovieHint' : 'sgFetchTvHint');
            if (!order.length) {
                if (hint) { hint.textContent = '没有可保存的顺序'; }
                sgToast('没有可保存的顺序', 'warn');
                return;
            }
            if (hint) { hint.textContent = '写入中…'; }
            serverPost('StrmGuard/Fetchers/Order', { Type: type, Order: order.join(';') }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                if (!hint) { return; }
                var msg = (d && d.message) || '已写入';
                if (d && d.errors && d.errors.length) { msg += '（失败 ' + d.errors.length + ' 条：' + d.errors.join('；') + '）'; }
                hint.textContent = msg;
                sgToast((type === 'Movie' ? '电影' : '剧集') + '获取器顺序：' + msg,
                    (d && d.errors && d.errors.length) ? 'warn' : 'ok');
            }, function () {
                if (hint) { hint.textContent = '写入失败（查看 Emby 日志）'; }
                sgToast('获取器顺序写入失败（查看 Emby 日志）', 'err');
            });
        }

        // ─────────────── 实验性：电影 / 电视剧分开开关多版本合并 ───────────────

        function triText(id) {
            var s = $id(id);
            if (!s || s.value === '') { return null; }
            return s.value === 'true';
        }

        function applyMultiVersion() {
            if (!sgConfirm('多版本合并会按所选策略重命名并合并同库内的多份文件，确定执行？', 'mv:apply')) { return; }
            var movies = triText('sgMvMovies');
            var tv = triText('sgMvTv');
            var out = $id('sgMvResult');
            if (movies === null && tv === null) {
                if (out) { out.textContent = '两项都选了「不改」，没有要写的值。'; }
                sgToast('两项都选了「不改」，没有要写的值', 'warn');
                return;
            }
            if (out) { out.textContent = '写入中…'; }

            // 先落盘勾选范围，再写库设置，避免服务端用的是旧范围
            saveScope(true).then(function () {
                return serverPost('StrmGuard/Libraries/MultiVersion', { Movies: movies, Tv: tv });
            }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                var msg = (d && d.message) || '已提交';
                if (d && d.changed && d.changed.length) { msg += '：' + d.changed.join('；'); }
                if (d && d.errors && d.errors.length) { msg += '｜失败 ' + d.errors.join('；'); }
                if (out) { out.textContent = msg; }
                sgToast(msg, (d && d.errors && d.errors.length) ? 'warn' : 'ok');
                loadLibraries();
            }, function () {
                if (out) { out.textContent = '写入失败（查看 Emby 日志）'; }
                sgToast('多版本策略写入失败（查看 Emby 日志）', 'err');
            });
        }

        // ─────────── 实验性：拼音首字母排序（0.1.25）───────────
        function pinyinRun(apply) {
            if (apply && !sgConfirm('会把 Emby 里的排序名批量改成拼音首字母，确定写入？', 'pinyin:apply')) { return; }
            var out = $id('sgPinyinResult');
            if (out) { out.textContent = apply ? '正在写排序名…' : '正在统计…'; }

            // 先整份保存（含刚才勾的开关与媒体库范围），再跑；旧版只 saveScope，
            // 导致「覆盖已有排序名」这类开关根本没用上
            save(true).then(function () {
                if (!apply) {
                    return ApiClient.getJSON(ApiClient.getUrl('StrmGuard/SortName'));
                }
                return serverPost('StrmGuard/SortName/Apply', {});
            }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                if (!out) { return; }
                if (!d) { out.textContent = '没有返回数据'; return; }
                if (!apply) {
                    var lines = ['范围内共 ' + d.total + ' 条：待改 ' + d.pending + ' 条，保留自定义 ' + d.keptCustom +
                        ' 条，拿不到首字母 ' + d.noLetter + ' 条'];
                    (d.sample || []).forEach(function (row) {
                        lines.push('· ' + row.name + ' → ' + row.target);
                    });
                    out.textContent = lines.join('\n');
                    sgToast('自检完成：共 ' + d.total + ' 条，待改 ' + d.pending + ' 条', d.pending ? 'warn' : 'ok');
                } else {
                    var msg = d.message || '已提交';
                    if (d.failed) { msg += '｜失败 ' + d.failed + ' 条（看 Emby 日志）'; }
                    if (d.sample && d.sample.length) { msg += '\n' + d.sample.join('\n'); }
                    out.textContent = msg;
                    sgToast(d.message || '已提交', d.failed ? 'warn' : 'ok');
                }
            }, function () {
                if (out) { out.textContent = '请求失败（看 Emby 日志 / 确认插件已启动）'; }
                sgToast('拼音排序请求失败（看 Emby 日志）', 'err');
            });
        }

        // ─────────── 查看缺少的集（0.1.26，媒体库页）───────────
        function loadMissingLibs() {
            var box = $id('sgMissingLibs');
            if (!box) { return; }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Libraries')).then(function (d) {
                var libs = (d && d.libraries) || [];
                if (!libs.length) { box.innerHTML = sgClean('<span class="sg-hint">没读到媒体库</span>'); return; }
                var html = '';
                libs.forEach(function (l) {
                    var id = l.id || l.itemId || '';
                    if (!id) { return; }
                    var label = (l.name || '?') + (l.type ? '（' + l.type + '）' : '');
                    html += '<label><input type="checkbox" class="sg-mlib" value="' + id + '" /><span>' + label + '</span></label>';
                });
                box.innerHTML = sgClean(html || '<span class="sg-hint">没读到可用的库 id</span>');
                if (!sgQuiet) { sgToast('已读取可勾选的库 ' + libs.length + ' 个', libs.length ? 'ok' : 'warn'); }
            }, function () {
                box.innerHTML = sgClean('<span class="sg-hint">读取媒体库失败</span>');
                sgToast('读取可勾选的库失败', 'err');
            });
        }

        function pickedMissingLibs() {
            var box = $id('sgMissingLibs');
            if (!box) { return ''; }
            var nodes = box.querySelectorAll('input.sg-mlib:checked');
            var ids = [];
            for (var i = 0; i < nodes.length; i++) { ids.push(nodes[i].value); }
            return ids.join(',');
        }

        function runMissingEpisodes() {
            var out = $id('sgMissingResult');
            var rows = $id('sgMissingRows');
            var ids = pickedMissingLibs();
            if (out) { out.textContent = '正在扫描季集号…'; }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/MissingEpisodes' + (ids ? '?LibraryIds=' + encodeURIComponent(ids) : '')))
                .then(function (d) {
                    if (out) { out.textContent = (d && d.message) || '没有返回数据'; }
                    sgToast((d && d.message) || '没有返回数据', (d && d.rows && d.rows.length) ? 'warn' : 'ok');
                    if (!rows) { return; }
                    var list = (d && d.rows) || [];
                    if (!list.length) {
                        rows.innerHTML = sgClean('<tr><td colspan="5">没有发现断档</td></tr>');
                        return;
                    }
                    rows.innerHTML = sgClean('');
                    list.forEach(function (r) {
                        var tr = document.createElement('tr');
                        var ck = document.createElement('td');
                        ck.className = 'sg-ck';
                        var box = document.createElement('input');
                        box.type = 'checkbox';
                        box.className = 'sg-miss';
                        box.setAttribute('data-id', r.id || '');
                        box.checked = true;   // 默认全选，点「补充元数据」就是补全部
                        ck.appendChild(box);
                        tr.appendChild(ck);
                        [r.name, r.episodes, r.missingCount, r.detail].forEach(function (v, idx) {
                            var td = document.createElement('td');
                            td.textContent = v === undefined || v === null ? '' : v;
                            if (idx === 2) { td.style.color = '#e0a37b'; }
                            tr.appendChild(td);
                        });
                        rows.appendChild(tr);
                    });
                }, function () {
                    if (out) { out.textContent = '查询失败（看 Emby 日志）'; }
                });
        }

        function pickedMissingSeries() {
            var rows = $id('sgMissingRows');
            if (!rows) { return ''; }
            var nodes = rows.querySelectorAll('input.sg-miss:checked');
            var ids = [];
            for (var i = 0; i < nodes.length; i++) {
                var v = nodes[i].getAttribute('data-id');
                if (v) { ids.push(v); }
            }
            return ids.join(',');
        }

        function fillMissingMetadata() {
            if (!sgConfirm('会把选中剧集的刮削标记重置并投递增量入库，等于对这些剧重刮一遍，确定？', 'missing:fill')) { return; }
            var out = $id('sgMissingResult');
            var ids = pickedMissingLibs();
            var series = pickedMissingSeries();
            if (!series) {
                if (out) { out.textContent = '先点「查询缺少的集」，再在结果里勾选要补的剧（默认全选）。'; out.style.color = '#e0a37b'; }
                sgToast('先点「查询缺少的集」，再勾选要补的剧', 'warn');
                return;
            }
            if (out) { out.textContent = '正在重置这些剧的刮削标记并投递增量入库…'; out.style.color = ''; }
            serverPost('StrmGuard/MissingEpisodes/Fill', { LibraryIds: ids, SeriesIds: series }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                var msg2 = (d && d.message) || '已提交';
                if (out) {
                    var msg = msg2;
                    if (d && d.sample && d.sample.length) { msg += '（' + d.sample.join('、') + '）'; }
                    out.textContent = msg;
                }
                sgToast(msg2, 'ok');
            }, function () {
                if (out) { out.textContent = '提交失败（看 Emby 日志）'; }
                sgToast('补充元数据提交失败（看 Emby 日志）', 'err');
            });
        }

        // ─────────── 豆瓣自检（0.1.25）───────────
        function testDouban() {
            var q = $id('sgDoubanQuery');
            var kind = $id('sgDoubanKind');
            var out = $id('sgDoubanResult');
            var name = q && q.value ? q.value.trim() : '';
            if (!name) {
                if (out) { out.textContent = '先填一个片名'; }
                sgToast('先在输入框里填一个片名再测', 'warn');
                return;
            }
            if (out) { out.textContent = '正在问豆瓣…'; }
            var url = ApiClient.getUrl('StrmGuard/Douban/Test') + '?Query=' + encodeURIComponent(name) +
                '&Kind=' + encodeURIComponent(kind ? kind.value : 'movie');
            ApiClient.getJSON(url).then(function (d) {
                if (!out) { return; }
                var lines = [d.message || ''];
                (d.candidates || []).forEach(function (c) {
                    lines.push('· ' + c.id + ' ' + c.title + '（' + (c.year || '?') + '）');
                });
                if (d.detail) {
                    lines.push('详情：' + d.detail.title + ' / ' + (d.detail.year || '?') + ' / 评分 ' +
                        d.detail.rating + ' / 简介 ' + (d.detail.hasOverview ? '有' : '无'));
                }
                if (d.error) { lines.push('错误：' + d.error); }
                out.textContent = lines.join('\n');
                var cand = (d.candidates || []).length;
                sgToast(d.error ? ('豆瓣返回错误：' + d.error) : ((d.message || '豆瓣查询完成') + (cand ? ('，候选 ' + cand + ' 个') : '')),
                    d.error ? 'err' : (cand ? 'ok' : 'warn'));
            }, function () {
                if (out) { out.textContent = '请求失败（看 Emby 日志）'; }
                sgToast('豆瓣查询失败：请求没发出去', 'err');
            });
        }

        // ─────────── 实验性：查看缺少的集（0.1.25）───────────
        function loadMissingEpisodes() {
            var out = $id('sgMissingResult');
            if (out) { out.textContent = '正在扫描季集号…'; }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/MissingEpisodes')).then(function (d) {
                if (!out) { return; }
                if (!d) { out.textContent = '没有返回数据'; return; }
                var lines = [d.message || ''];
                (d.rows || []).forEach(function (r) {
                    lines.push('· ' + r.name + '（已入库 ' + r.episodes + ' 集，缺 ' + r.missingCount + '）：' + r.detail);
                });
                out.textContent = lines.join('\n');
            }, function () {
                if (out) { out.textContent = '扫描失败（看 Emby 日志）'; }
            });
        }

        // ─────────────── 按钮绑定 ───────────────
        var libReloadBtn = $id('sgLibReload');
        if (libReloadBtn) { sgBind(libReloadBtn, '重新读取媒体库列表…', loadLibraries); }
        var libReloadBtn2 = $id('sgLibReload2');
        if (libReloadBtn2) { sgBind(libReloadBtn2, '重新读取媒体库列表…', loadLibraries); }
        var libSaveBtn = $id('sgLibSave');
        if (libSaveBtn) { sgBind(libSaveBtn, '保存媒体库范围…', function () { saveScope(false); }); }
        var libSaveBtn2 = $id('sgLibSave2');
        if (libSaveBtn2) { sgBind(libSaveBtn2, '保存媒体库范围…', function () { saveScope(false); }); }

        var libAllBtn = $id('sgLibAll');
        if (libAllBtn) { sgBind(libAllBtn, '全选所有媒体库（等于不限制）', function () { setAllChecks(true); commitScope(); }); }
        var libNoneBtn = $id('sgLibNone');
        if (libNoneBtn) { sgBind(libNoneBtn, '已清空勾选（0 个库等于全部库）', function () { setAllChecks(false); commitScope(); }); }

        var libOnlyMovie = $id('sgLibOnlyMovie');
        if (libOnlyMovie) { sgBind(libOnlyMovie, '只勾选电影库', function () { pickByType('movies'); }); }
        var libOnlyTv = $id('sgLibOnlyTv');
        if (libOnlyTv) { sgBind(libOnlyTv, '只勾选剧集库', function () { pickByType('tvshows'); }); }

        var fetchMovieSave = $id('sgFetchMovieSave');
        if (fetchMovieSave) { sgBind(fetchMovieSave, '保存电影元数据获取器顺序…', function () { saveFetcherOrder('Movie'); }); }
        var fetchTvSave = $id('sgFetchTvSave');
        if (fetchTvSave) { sgBind(fetchTvSave, '保存剧集元数据获取器顺序…', function () { saveFetcherOrder('Series'); }); }
        var fetchReload = $id('sgFetchReload');
        if (fetchReload) { sgBind(fetchReload, '重新读取元数据获取器…', loadFetchers); }

        var mvApply = $id('sgMvApply');
        if (mvApply) { sgBind(mvApply, '应用多版本合并策略…', applyMultiVersion); }

        var pyPreview = $id('sgPinyinPreview');
        if (pyPreview) { sgBind(pyPreview, '预览拼音排序（不写入）…', function () { pinyinRun(false); }); }
        var pyApply = $id('sgPinyinApply');
        if (pyApply) { sgBind(pyApply, '写入拼音排序…', function () { pinyinRun(true); }); }
        var dbBtn = $id('sgDoubanTest');
        if (dbBtn) { sgBind(dbBtn, '测试豆瓣是否可用…', testDouban); }
        var missBtn = $id('sgMissingRun');
        if (missBtn) { sgBind(missBtn, '查询缺少的集…', runMissingEpisodes); }
        var missFill = $id('sgMissingFill');
        if (missFill) { sgBind(missFill, '补充缺失集的元数据…', fillMissingMetadata); }

        var libApplyBtn = $id('sgLibApply');
        if (libApplyBtn) { sgBind(libApplyBtn, '把勾选库的设置写入 Emby…', applyLibraryOptions); }

        var openSubBtn = $id('sgOpenSubTest');
        if (openSubBtn) { sgBind(openSubBtn, '测试 OpenSubtitles Key…', testOpenSubtitles); }

        var verBtn = $id('sgVerCheck');
        if (verBtn) { sgBind(verBtn, '检测 GitHub 新版本…', function () { loadVersion(true); }); }

        var diagBtn = $id('sgDiag');
        if (diagBtn) { sgBind(diagBtn, '导出诊断信息…', exportDiagnostics); }

        var proxyBtn = $id('sgProxyTest');
        if (proxyBtn) { sgBind(proxyBtn, '写入代理配置并覆盖获取器…', function () { applyProxy(); }); }
        var proxyDirectBtn = $id('sgProxyTestDirect');
        if (proxyDirectBtn) { sgBind(proxyDirectBtn, '直连对照测试…', function () { testProxy(true); }); }

        // data-run / data-reset 由上面的 document 委托统一处理，这里不再逐个挂 onclick

        renderSubPicker();
        bindPools();
        bindFieldRanges();
        load();
        loadVersion(false);
        setTimeout(refreshStatus, 800);
        setTimeout(loadHealth, 1200);
        setTimeout(loadLibraries, 1400);
        renderPluginSubLang();
        setTimeout(loadFetchers, 1800);
        setTimeout(loadProviderProxyState, 2000);
        setTimeout(loadMissingLibs, 2200);
        return true;
    }

    // 控制器工厂：viewmanager 会 new 它，并在原型缺少 onResume 时自动套上 baseview
    return function (view) {
        currentView = view;
        // 控制器有可能比 HTML 先进 DOM，找不到页面节点就每 50ms 重试，最多 6 秒
        var tries = 0;
        function boot() {
            var ok = false;
            try { ok = initPage(); } catch (e) { console.error('StrmGuard page init failed: ' + e); }
            if (ok === true) { return; }
            tries++;
            if (tries > 120) { return; }
            setTimeout(boot, 50);
        }
        boot();
    };
});
/* ===== SG-UI-CD-JS-BEGIN ===== */

(function () {
  if (window.__sgUiCd) { return; }
  window.__sgUiCd = 1;

  var HINT_KEYS = ['管的是', '参考值', '推荐', '提醒', '代价', '影响面', '注意'];
  var HINT_RE = new RegExp('(^|[。；;\n]\s*)(' + HINT_KEYS.join('|') + ')(\s*[：:]?)', 'g');

  function decorateHints(root) {
    var hints = root.querySelectorAll('.sg-hint');
    for (var i = 0; i < hints.length; i++) {
      var h = hints[i];
      if (h.getAttribute('data-sgk')) { continue; }
      h.setAttribute('data-sgk', '1');
      var walker = document.createTreeWalker(h, NodeFilter.SHOW_TEXT, null, false);
      var nodes = [], n;
      while ((n = walker.nextNode())) { nodes.push(n); }
      for (var k = 0; k < nodes.length; k++) {
        var node = nodes[k], raw = node.nodeValue;
        if (!raw || !/(管的是|参考值|推荐|提醒|代价|影响面|注意)/.test(raw)) { continue; }
        var html = raw.replace(HINT_RE, function (m, p1, p2, p3) {
          return p1 + '<span class="sg-k">' + p2 + (p3 || '').trim() + '</span> ';
        });
        if (html === raw) { continue; }
        var s = document.createElement('span');
        s.innerHTML = sgClean(html);
        node.parentNode.replaceChild(s, node);
      }
    }
  }

  function buildChips(panel) {
    if (!panel || panel.querySelector(':scope > .sg-chips')) { return; }
    var secs = panel.querySelectorAll(':scope > .sg-sec');
    if (secs.length < 2) { return; }
    var bar = document.createElement('div');
    bar.className = 'sg-chips';
    var chips = [];
    for (var i = 0; i < secs.length; i++) {
      var h = secs[i].querySelector(':scope > h3');
      if (!h) { continue; }
      if (!secs[i].id) { secs[i].id = (panel.id || 'sgp') + '-sec' + i; }
      var b = document.createElement('button');
      b.type = 'button';
      b.className = 'sg-chip';
      b.textContent = h.textContent.replace(/（.*?）/g, '').trim();
      b.setAttribute('data-target', secs[i].id);
      b.addEventListener('click', function () {
        var el = document.getElementById(this.getAttribute('data-target'));
        if (!el) { return; }
        /* scrollIntoView 会自己找最近的可滚祖先，Emby 把内容套在带 overflow 的容器里也能滚；
           原来写死 window.scrollTo，滚动条不在 window 上时就是「点了没反应」 */
        try { el.scrollIntoView({ block: 'start', behavior: 'smooth' }); }
        catch (err) { el.scrollIntoView(true); }
      });
      bar.appendChild(b);
      chips.push({ btn: b, sec: secs[i] });
    }
    if (!chips.length) { return; }
    panel.insertBefore(bar, panel.firstChild);

    // 滚动时高亮当前分区
    var ticking = false;
    function onScroll() {
      if (ticking) { return; }
      ticking = true;
      window.requestAnimationFrame(function () {
        ticking = false;
        var best = null, bestTop = -1e9;
        for (var j = 0; j < chips.length; j++) {
          var top = chips[j].sec.getBoundingClientRect().top;
          if (top - 110 <= 0 && top > bestTop) { bestTop = top; best = chips[j]; }
        }
        if (!best) { best = chips[0]; }
        for (var t = 0; t < chips.length; t++) {
          chips[t].btn.classList.toggle('on', chips[t] === best);
        }
      });
    }
    document.addEventListener('scroll', onScroll, { capture: true, passive: true });
    onScroll();
  }

  function markSections(root) {
    var secs = root.querySelectorAll('.sg-sec');
    for (var i = 0; i < secs.length; i++) {
      var h = secs[i].querySelector(':scope > h3');
      if (!h) { continue; }
      var t = h.textContent || '';
      if (t.indexOf('高风险') >= 0 || t.indexOf('删除') >= 0) { secs[i].classList.add('sg-danger'); }
      var pid = (secs[i].parentElement && secs[i].parentElement.id) || '';
      if (pid === 'sgPanel-home' && t.indexOf('总开关') >= 0) {
        secs[i].classList.add('sg-switchgrid');
      }
      if (pid === 'sgPanel-lab' && t.indexOf('高风险') < 0 && !secs[i].getAttribute('data-sgb')) {
        secs[i].classList.add('sg-beta'); secs[i].setAttribute('data-sgb', '1');
      }
    }
  }

  function fillEmptyTables(root) {
    var tables = root.querySelectorAll('table.sg-table');
    for (var i = 0; i < tables.length; i++) {
      var tb = tables[i].tBodies[0];
      if (!tb) { continue; }
      var rows = tb.rows, real = 0;
      for (var r = 0; r < rows.length; r++) {
        if (!rows[r].classList.contains('sg-empty')) { real++; }
      }
      var hasEmpty = !!tb.querySelector('tr.sg-empty');
      if (real === 0 && !hasEmpty) {
        var cols = tables[i].tHead && tables[i].tHead.rows[0] ? tables[i].tHead.rows[0].cells.length : 3;
        var tr = document.createElement('tr');
        tr.className = 'sg-empty';
        var td = document.createElement('td');
        td.colSpan = cols;
        td.textContent = '还没有记录';
        tr.appendChild(td);
        tb.appendChild(tr);
      } else if (real > 0 && hasEmpty) {
        var e = tb.querySelector('tr.sg-empty');
        if (e) { e.parentNode.removeChild(e); }
      }
    }
  }

  function paint() {
    var page = document.getElementById('StrmGuardPage');
    if (!page) { return; }
    decorateHints(page);
    markSections(page);
    fillEmptyTables(page);
    var panels = page.querySelectorAll('.sg-panel');
    for (var i = 0; i < panels.length; i++) { buildChips(panels[i]); }
    // 「配置已载入」这类一次性提示 3 秒后淡出，别一直占着顶部
    var st = document.getElementById('sgStatus');
    if (st && !st.getAttribute('data-faded')) {
      st.setAttribute('data-faded', '1');
      setTimeout(function () { if (st.textContent && st.textContent.length < 24) { st.style.opacity = '0'; } }, 3000);
    }
  }

  var timer = null;
  function schedule() {
    if (timer) { clearTimeout(timer); }
    timer = setTimeout(paint, 200);
  }

  function boot() {
    paint();
    var page = document.getElementById('StrmGuardPage');
    if (!page) { return; }
    var mo = new MutationObserver(function () { schedule(); });
    mo.observe(page, { childList: true, subtree: true });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    setTimeout(boot, 600);
  }
})();
/* ===== SG-UI-CD-JS-END ===== */
/* ===== SG-UI-EF-JS-BEGIN ===== */
(function () {
  'use strict';
  function txt(el) { return (el.textContent || '').replace(/\s+/g, ' ').trim(); }

  function relayout() {
    var page = document.getElementById('StrmGuardPage');
    if (!page) { return; }

    var secs = page.querySelectorAll('.sg-panel .sg-sec');
    var multi = null, sub = null;
    for (var i = 0; i < secs.length; i++) {
      var s = secs[i];
      var h = s.querySelector(':scope > h3');
      if (!h) { continue; }
      var t = txt(h);
      if (t.indexOf('元数据获取器顺序') >= 0) {
        s.classList.add('sg-2col'); s.classList.add('sg-fetchcols');
      } else if (t.indexOf('多源聚合') >= 0) {
        s.classList.add('sg-2col'); multi = s;
      } else if (t.indexOf('字幕（OpenSubtitles）') >= 0 || t.indexOf('字幕(OpenSubtitles)') >= 0) {
        sub = s;
      }
    }

    /* 把「字幕」整块并进多源聚合，做成带小标题的子网格 */
    if (multi && sub && !multi.querySelector('.sg-subgrid')) {
      var grid = document.createElement('div');
      grid.className = 'sg-subgrid';
      var title = document.createElement('div');
      title.className = 'sg-sub';
      title.textContent = '字幕（OpenSubtitles）';
      grid.appendChild(title);
      var kids = Array.prototype.slice.call(sub.children);
      for (var k = 0; k < kids.length; k++) {
        if (kids[k].tagName === 'H3') { continue; }
        grid.appendChild(kids[k]);
      }
      multi.appendChild(grid);
      if (sub.parentNode) { sub.parentNode.removeChild(sub); }
    }

    /* 字幕后并进「多源聚合」后，把页内 chips 里那条「字幕」摘掉，避免死链 */
    var chips = page.querySelectorAll('.sg-chip');
    for (var c = 0; c < chips.length; c++) {
      var ct = txt(chips[c]);
      if (ct === '字幕' || (ct.indexOf('字幕') === 0 && ct.length <= 12)) {
        chips[c].parentNode.removeChild(chips[c]);
      }
    }
  }

  function boot() { try { relayout(); } catch (e) {} }
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
  /* 页签切换 / 数据重绘后再校正一次（幂等，字幕块已搬走就不再执行） */
  document.addEventListener('click', function (e) {
    var t = e.target;
    if (t && t.closest && t.closest('.sg-tab')) { setTimeout(boot, 60); }
  }, true);
})();
/* ===== SG-UI-EF-JS-END ===== */


