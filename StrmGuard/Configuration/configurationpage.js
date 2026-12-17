// STRM Guard 配置页控制器（Emby 4.9 / 4.10 通用写法）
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

        var pluginId = '9f2c1d5a-6b34-4c8e-9a11-7d3f0c2b6a41';
        var boolFields = ['EnableInventory', 'EnableProbe', 'EnableScrape', 'EnableSubtitle', 'EnableSourceOverride',
            'ReportFileSystemChanged', 'QueueFullLibraryScan', 'DeleteMissingItems', 'ValidateStrmTargets',
            'QuietHoursEnabled', 'ProbeOnlyMissingStreams', 'WriteNfo', 'DownloadImages',
            'OverwriteExistingNfo', 'OverwriteExistingPoster', 'SubtitleSkipIfExists', 'SubtitleConvertToUtf8',
            'EnableMediaInfoCache', 'MediaInfoRestoreBeforeProbe', 'EnableMultiVersion', 'MultiVersionDryRun',
            'MultiVersionRenameCompanions', 'EnablePosterFill', 'PauseOnPlayback', 'EnableMaintenance',
            'EnableDouban', 'DoubanFetchDetail', 'EnableOmdb', 'EnableFanart', 'PreferFanartBackdrop',
            'WriteClearlogo', 'EnableLanProxy', 'ProxyUseRedirect'];
        var numberFields = ['InventoryBatchSize', 'InventoryBatchDelayMs', 'PerHostRequestsPerMinute',
            'StrictHostRequestsPerMinute', 'PerHostConcurrency', 'RequestTimeoutMs', 'BreakerFailureThreshold',
            'BreakerCooldownSeconds', 'QuietHoursStartHour', 'QuietHoursEndHour', 'ProbePerMinute',
            'ProbeMaxPerRun', 'ScrapePerMinute', 'SubtitlePerMinute', 'MediaInfoCachePerRun', 'PosterFillPerRun',
            'DoubanPerMinute', 'ProxyLinkTtlMinutes'];
        var textFields = ['StrmRoots', 'ExcludeFolders', 'StrictHosts', 'TmdbApiKey', 'TmdbLanguage',
            'TmdbFallbackLanguage', 'PosterSize', 'BackdropSize', 'OpenSubtitlesApiKey',
            'OpenSubtitlesUsername', 'OpenSubtitlesPassword', 'SubtitleLanguages',
            'OmdbApiKey', 'FanartApiKey', 'ProxyBaseUrl', 'ProxySecret', 'MultiVersionMode'];

        function setStatus(text) {
            var node = $id('sgStatus');
            if (node) { node.textContent = text || ''; }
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
                setStatus('配置已载入');
            }, function () {
                setStatus('读取配置失败');
            });
        }

        function save() {
            setStatus('保存中…');
            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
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

                ApiClient.updatePluginConfiguration(pluginId, config).then(function (result) {
                    Dashboard.processPluginConfigurationUpdateResult(result);
                    setStatus('已保存（部分改动需重启 Emby 生效）');
                }, function () {
                    setStatus('保存失败');
                });
            });
        }

        function refreshStatus() {
            var url = ApiClient.getUrl('StrmGuard/Status');
            ApiClient.getJSON(url).then(function (data) {
                var t = data.totals || {};
                var totals = $id('sgTotals');
                if (totals) {
                    totals.textContent =
                        '记录 ' + (t.records || 0) + ' 条｜正常 ' + (t.ok || 0) + '｜死链 ' + (t.dead || 0) +
                        '｜已探测 ' + (t.probed || 0) + '｜已刮削 ' + (t.scraped || 0) + '｜已配字幕 ' + (t.subtitled || 0) +
                        '｜静默时段' + ((data.quietHours && data.quietHours.active) ? '生效中' : '未生效');
                }

                var tbody = $id('sgHosts');
                if (!tbody) { return; }
                tbody.innerHTML = '';
                (data.hosts || []).forEach(function (h) {
                    var tr = document.createElement('tr');
                    tr.innerHTML = '<td>' + h.Host + '</td><td>' + h.LimitPerMinute + '</td><td>' + h.Requests +
                        '</td><td>' + h.Failures + '</td><td>' + h.BreakerTrips + '</td><td>' +
                        h.CooldownRemainingSeconds + '</td><td>' + (h.LastError || '') + '</td>';
                    tbody.appendChild(tr);
                });
            }, function () {
                setStatus('状态接口不可用');
            });
        }

        function runTask(name) {
            setStatus('已提交任务：' + name);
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
            setStatus('重置中：' + what);
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('StrmGuard/Reset'),
                data: JSON.stringify({ What: what }),
                contentType: 'application/json'
            }).then(function () {
                refreshStatus();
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
                    tbody.innerHTML = '';
                    (d.items || []).forEach(function (i) {
                        var tr = document.createElement('tr');
                        tr.innerHTML = '<td>' + i.label + '</td><td>' + i.current + '</td><td>' + i.recommended +
                            '</td><td>' + (i.safeToApply ? '是' : '否（需人工判断）') + '</td><td>' + (i.reason || '') + '</td>';
                        tbody.appendChild(tr);
                    });
                }
                var warn = $id('sgHealthWarn');
                if (warn) { warn.textContent = (d.warnings || []).join('；'); }
            }, function () {
                if (health) { health.textContent = '体检接口不可用（需要 Emby 4.9+ 且已登录管理员）'; }
            });
        }

        function serverPost(path, body) {
            return ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl(path),
                data: JSON.stringify(body || {}),
                contentType: 'application/json'
            });
        }

        var healthBtn = $id('sgHealthBtn');
        if (healthBtn) { healthBtn.onclick = loadHealth; }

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

        // ─────── 横向功能分区：切页签 / 保存 / 立即执行 ───────
        // 之前是给每个节点挂 onclick，一旦控制器构造时 HTML 还没进 DOM（或 DOM 被重插）就全哑掉。
        // 改成 document 级事件委托 + 每次查询都重新定位页面节点，两个时序问题一起消掉。
        function switchTab(key) {
            if (!key) { return; }
            $$('.sg-tab').forEach(function (t) {
                if (t.getAttribute('data-tab') === key) { t.classList.add('active'); t.setAttribute('aria-selected', 'true'); }
                else { t.classList.remove('active'); t.setAttribute('aria-selected', 'false'); }
            });
            $$('.sg-panel').forEach(function (p) {
                if (p.id === 'sgPanel-' + key) { p.classList.add('active'); }
                else { p.classList.remove('active'); }
            });
            try { sessionStorage.setItem('sgTab', key); } catch (e) { }
        }

        function onDocClick(ev) {
            var el = ev.target;
            if (!el || !el.closest) { return; }
            if (!el.closest('#StrmGuardPage')) { return; }

            var tab = el.closest('.sg-tab');
            if (tab) { ev.preventDefault(); switchTab(tab.getAttribute('data-tab')); return; }

            var saveBtn = el.closest('[data-save]');
            if (saveBtn) { ev.preventDefault(); save(); return; }

            var runBtn = el.closest('[data-run]');
            if (runBtn) { ev.preventDefault(); runTask(runBtn.getAttribute('data-run')); return; }

            var resetBtn = el.closest('[data-reset]');
            if (resetBtn) { ev.preventDefault(); reset(resetBtn.getAttribute('data-reset')); return; }
        }

        if (!delegateBound) {
            delegateBound = true;
            document.addEventListener('click', onDocClick, true);
        }

        // 上次停在哪一页就还停在哪一页
        try {
            var lastTab = sessionStorage.getItem('sgTab');
            if (lastTab) { switchTab(lastTab); }
        } catch (e) { }

        var reloadBtn = $id('sgReload');
        if (reloadBtn) { reloadBtn.onclick = load; }
        var statusBtn = $id('sgStatusBtn');
        if (statusBtn) { statusBtn.onclick = refreshStatus; }

        // ─────── 媒体库范围 / 批量媒体库设置 ───────
        var sgLibraries = [];

        function libHint(text) {
            var node = $id('sgLibHint');
            if (node) { node.textContent = text || ''; }
        }

        function renderLibraries(scope, mode) {
            var tbody = $id('sgLibRows');
            if (!tbody) { return; }
            tbody.innerHTML = '';
            if (!sgLibraries.length) {
                tbody.innerHTML = '<tr><td colspan="7">没有读到媒体库</td></tr>';
                return;
            }
            var set = {};
            (scope || []).forEach(function (s) { set[s] = true; });
            sgLibraries.forEach(function (lib) {
                var tr = document.createElement('tr');
                var checked = (mode === 'all') ? true : !!set[lib.id];
                tr.innerHTML = '<td><input type="checkbox" class="sg-lib" data-id="' + (lib.id || '') + '"' +
                    (checked ? ' checked' : '') + (lib.writable ? '' : ' disabled') + ' /></td>' +
                    '<td>' + (lib.name || '') + '</td>' +
                    '<td>' + (lib.type || '-') + '</td>' +
                    '<td style="max-width:420px;word-break:break-all">' + (lib.paths || []).join('<br/>') + '</td>' +
                    '<td>' + (lib.realtime ? '开' : '关') + '</td>' +
                    '<td>' + (lib.tmdb ? '开' : '关') + '</td>' +
                    '<td>' + (lib.multiVersionByMetadata ? '开' : '关') + '</td>';
                tbody.appendChild(tr);
            });
        }

        function loadLibraries() {
            var tbody = $id('sgLibRows');
            if (tbody) { tbody.innerHTML = '<tr><td colspan="7">读取中…</td></tr>'; }
            ApiClient.getJSON(ApiClient.getUrl('StrmGuard/Libraries')).then(function (d) {
                sgLibraries = d.libraries || [];
                renderLibraries(d.scope || [], d.scopeMode);
                var writable = sgLibraries.filter(function (l) { return l.writable; }).length;
                libHint((d.scopeMode === 'all' ? '当前：全部媒体库（未设范围）' : '当前：已选 ' + (d.scope || []).length + ' 个库') +
                    '｜可写库 ' + writable + '/' + sgLibraries.length +
                    (writable < sgLibraries.length ? '（灰掉的库在当前 Emby 上不支持批量写入）' : ''));
            }, function () {
                if (tbody) { tbody.innerHTML = '<tr><td colspan="7">读取失败（需要管理员登录）</td></tr>'; }
            });
        }

        function selectedLibraryIds() {
            var ids = [];
            Array.prototype.forEach.call($$('.sg-lib'), function (box) {
                if (box.checked && !box.disabled && box.getAttribute('data-id')) { ids.push(box.getAttribute('data-id')); }
            });
            return ids;
        }

        function applyScope() {
            var ids = selectedLibraryIds();
            var total = $$('.sg-lib').length;
            // 全选 = 留空（等价于「全部库」，以后新增的库也自动纳入）
            var payload = (total > 0 && ids.length === total) ? '' : ids.join(';');
            libHint('保存范围…');
            serverPost('StrmGuard/Libraries/Scope', { Ids: payload }).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                libHint((d && d.message) || '已保存');
                loadLibraries();
            }, function () {
                libHint('保存失败');
            });
        }

        function triValue(id) {
            var input = $id(id);
            if (!input || input.value === '') { return null; }
            return input.value === 'true';
        }

        function applyLibraryOptions() {
            var ids = selectedLibraryIds();
            var subLangs = $id('sgLibSubLangs');
            var metaLang = $id('sgLibMetaLang');
            var body = {
                Ids: ids.join(';'),
                RealtimeMonitor: triValue('sgLibRealtime'),
                EnableTmdb: triValue('sgLibTmdb'),
                MultiVersionByMetadata: triValue('sgLibMultiVersion'),
                SaveLocalMetadata: triValue('sgLibSaveLocal'),
                SubtitleLanguages: subLangs ? subLangs.value : '',
                PreferredMetadataLanguage: metaLang ? metaLang.value : ''
            };

            libHint('写入媒体库设置…');
            serverPost('StrmGuard/Libraries/Apply', body).then(function (r) {
                var d = typeof r === 'string' ? JSON.parse(r) : r;
                var lines = [];
                if (d && d.message) { lines.push(d.message); }
                if (d && d.changed && d.changed.length) { lines.push(d.changed.join('；')); }
                if (d && d.errors && d.errors.length) { lines.push('失败：' + d.errors.join('；')); }
                libHint(lines.join(' ｜ '));
                loadLibraries();
            }, function () {
                libHint('写入失败（查看 Emby 日志）');
            });
        }

        var libReloadBtn = $id('sgLibReload');
        if (libReloadBtn) { libReloadBtn.onclick = loadLibraries; }
        var libSaveBtn = $id('sgLibSave');
        if (libSaveBtn) { libSaveBtn.onclick = applyScope; }
        var libApplyBtn = $id('sgLibApply');
        if (libApplyBtn) { libApplyBtn.onclick = applyLibraryOptions; }
        var libAllBtn = $id('sgLibAll');
        if (libAllBtn) {
            libAllBtn.onclick = function () {
                Array.prototype.forEach.call($$('.sg-lib'), function (box) {
                    if (!box.disabled) { box.checked = true; }
                });
            };
        }
        var libNoneBtn = $id('sgLibNone');
        if (libNoneBtn) {
            libNoneBtn.onclick = function () {
                Array.prototype.forEach.call($$('.sg-lib'), function (box) { box.checked = false; });
            };
        }

        // data-run / data-reset 由上面的 document 委托统一处理，这里不再逐个挂 onclick

        load();
        setTimeout(refreshStatus, 800);
        setTimeout(loadHealth, 1200);
        setTimeout(loadLibraries, 1400);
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
