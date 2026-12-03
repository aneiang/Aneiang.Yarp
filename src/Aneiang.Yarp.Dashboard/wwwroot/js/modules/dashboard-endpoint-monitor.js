/**
 * Endpoint monitor: slow and error lists with server-side pagination.
 */
(function () {
    'use strict';

    var isEn = function () {
        var locale = document.documentElement.lang;
        if (window.DashboardI18n && window.DashboardI18n.getLocale) {
            locale = window.DashboardI18n.getLocale();
        }
        return locale === 'en-US';
    };
    var t = function (zh, en) { return isEn() ? en : zh; };

    var EndpointMonitorModule = {
        initialized: false,
        _settings: null,
        _pageSize: 10,
        _state: {
            slow: { page: 1, total: 0 },
            error: { page: 1, total: 0 }
        },
        _loading: { slow: false, error: false },

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.EndpointMonitorModule = this;

            var self = this;
            var windowEl = document.getElementById('monitor-window');
            var refreshBtn = document.getElementById('monitor-refresh');
            var saveBtn = document.getElementById('setting-save');

            if (windowEl) windowEl.addEventListener('change', function () { self.reloadAll(); });
            if (refreshBtn) refreshBtn.addEventListener('click', function () { self.reloadAll(); });
            if (saveBtn) saveBtn.addEventListener('click', function () { self.saveSettings(); });

            ['slow', 'error'].forEach(function (kind) {
                var pager = document.getElementById(kind + '-pager');
                if (!pager) return;
                pager.addEventListener('click', function (e) {
                    var btn = e.target.closest('button[data-page]');
                    if (!btn || btn.disabled) return;
                    var page = parseInt(btn.getAttribute('data-page'), 10);
                    if (!page || page === self._state[kind].page) return;
                    self._state[kind].page = page;
                    self.loadPanel(kind);
                });
                pager.addEventListener('change', function (e) {
                    var select = e.target.closest('select[data-page-size]');
                    if (!select) return;
                    self._pageSize = parseInt(select.value, 10) || 10;
                    self.reloadAll();
                });
            });

            this.loadSettings();
            this.reloadAll();
        },

        loadSettings: async function () {
            try {
                var s = await window.DashboardApi.get('/api/monitor/settings') || {};
                this._settings = s;
                this.setInput('setting-slow-ms', s.slowThresholdMs);
                this.setInput('setting-window-min', s.windowMinutes);
                this.setInput('setting-502-threshold', s.offline502Threshold);
                this.setInput('setting-bucket-min', s.bucketMinutes);
                this.updateThresholdLabel();
            } catch (e) {
                console.error('[EndpointMonitor] settings load failed:', e);
            }
        },

        setInput: function (id, value) {
            var el = document.getElementById(id);
            if (el && value != null) el.value = value;
        },

        saveSettings: async function () {
            var self = this;
            var value = function (id, fallback) {
                var el = document.getElementById(id);
                var n = parseInt((el || {}).value, 10);
                return isNaN(n) ? fallback : n;
            };
            var payload = {
                slowThresholdMs: value('setting-slow-ms', 2000),
                windowMinutes: value('setting-window-min', 5),
                offline502Threshold: value('setting-502-threshold', 3),
                timelineHours: 12,
                bucketMinutes: value('setting-bucket-min', 5)
            };
            try {
                await window.DashboardApi.put('/api/monitor/settings', payload);
                self._settings = payload;
                self.updateThresholdLabel();
                await self.reloadAll();
                if (window.DashboardDOM && window.DashboardDOM.showMessage) {
                    window.DashboardDOM.showMessage(t('设置已保存', 'Settings saved'), 'success');
                }
            } catch (e) {
                console.error('[EndpointMonitor] settings save failed:', e);
                if (window.DashboardDOM && window.DashboardDOM.showMessage) {
                    window.DashboardDOM.showMessage(t('保存失败', 'Save failed'), 'error');
                }
            }
        },

        updateThresholdLabel: function () {
            var label = document.getElementById('slow-threshold-label');
            if (!label || !this._settings || !(this._settings.slowThresholdMs > 0)) return;
            label.textContent = (isEn() ? 'Slow ≥ ' : '慢请求 ≥ ') +
                this.formatMs(this._settings.slowThresholdMs);
        },

        reloadAll: async function () {
            this._state.slow.page = 1;
            this._state.error.page = 1;
            var btn = document.getElementById('monitor-refresh');
            if (btn) btn.classList.add('is-spinning');
            try {
                await Promise.all([this.loadPanel('slow'), this.loadPanel('error')]);
            } finally {
                if (btn) btn.classList.remove('is-spinning');
            }
        },

        loadPanel: async function (kind) {
            if (this._loading[kind]) return;
            this._loading[kind] = true;
            var columnCount = kind === 'slow' ? 6 : 5;
            var body = document.getElementById(kind + '-endpoint-body');
            if (body) {
                body.innerHTML = '<tr><td colspan="' + columnCount + '" class="mon-empty">' +
                    t('加载中...', 'Loading...') + '</td></tr>';
            }

            var minutes = parseInt(
                (document.getElementById('monitor-window') || {}).value || '60', 10
            );
            var params = {
                minutes: minutes,
                page: this._state[kind].page,
                pageSize: this._pageSize
            };
            var url = kind === 'slow'
                ? '/api/monitor/endpoints/slow'
                : '/api/monitor/endpoints/errors';

            try {
                var result = await window.DashboardApi.get(url, params) || {};
                var totalPages = result.totalPages || 0;
                if (totalPages > 0 && this._state[kind].page > totalPages) {
                    this._state[kind].page = totalPages;
                    await this.loadPanel(kind);
                    return;
                }
                this._state[kind].total = result.total || 0;
                this.renderBody(kind, result);
                this.renderPager(kind, result);
                this.renderSummary(result.summary);
                this.updateThresholdLabel();

                var hint = document.getElementById('monitor-hint');
                if (hint) {
                    hint.style.display =
                        this._state.slow.total === 0 && this._state.error.total === 0
                            ? 'block' : 'none';
                }
            } catch (e) {
                console.error('[EndpointMonitor] load failed:', e);
                if (body) {
                    body.innerHTML = '<tr><td colspan="' + columnCount + '" class="mon-empty">' +
                        t('加载失败，请稍后重试', 'Load failed. Try again.') + '</td></tr>';
                }
            } finally {
                this._loading[kind] = false;
            }
        },

        renderSummary: function (summary) {
            if (!summary) return;
            this.setText('kpi-slow-count', this.number(summary.slowCount));
            this.setText('kpi-error-count', this.number(summary.errorCount));
            this.setText('kpi-persistent-count', this.number(summary.persistentCount));
            this.setText('kpi-gateway-errors', this.number(summary.gatewayErrorCount));
        },

        setText: function (id, value) {
            var el = document.getElementById(id);
            if (el) el.textContent = value;
        },

        number: function (value) {
            return (Number(value) || 0).toLocaleString(isEn() ? 'en-US' : 'zh-CN');
        },

        formatMs: function (ms) {
            var n = Number(ms) || 0;
            if (isEn()) {
                return n >= 1000 ? (n / 1000).toFixed(2) + ' s' : Math.round(n) + ' ms';
            }
            return n >= 1000 ? (n / 1000).toFixed(2) + ' 秒' : Math.round(n) + ' 毫秒';
        },

        escape: function (value) {
            return String(value == null ? '' : value)
                .replace(/&/g, '&amp;').replace(/</g, '&lt;')
                .replace(/>/g, '&gt;').replace(/"/g, '&quot;')
                .replace(/'/g, '&#39;');
        },

        renderBody: function (kind, result) {
            var body = document.getElementById(kind + '-endpoint-body');
            if (!body) return;
            var items = result.items || [];
            if (!items.length) {
                body.innerHTML = '<tr><td colspan="' + (kind === 'slow' ? 6 : 5) +
                    '" class="mon-empty"><i class="bi bi-inbox"></i>' +
                    t('当前范围没有符合条件的接口', 'No endpoints match this window.') + '</td></tr>';
                return;
            }

            var self = this;
            body.innerHTML = items.map(function (item) {
                var routeText = item.routeIds && item.routeIds.length
                    ? (isEn() ? 'Routes: ' : '路由：') + self.escape(item.routeIds.join(', '))
                    : '';
                var sub = routeText
                    ? '<div class="mon-sub">' + routeText + '</div>'
                    : '';
                if (kind === 'slow' && item.activeBuckets > 0) {
                    sub += '<div class="mon-sub">' +
                        t('慢请求覆盖 ', 'Slow in ') + self.number(item.slowBuckets) +
                        ' / ' + self.number(item.activeBuckets) +
                        t(' 个时间桶', ' time buckets') + '</div>';
                }
                var pathCell = '<div class="mon-path">' +
                    '<span class="mon-method">' + self.escape(item.method) + '</span>' +
                    '<code>' + self.escape(item.path) + '</code>' + sub +
                    (kind === 'slow'
                        ? '<div class="mon-meter"><span style="width:' +
                            Math.min(100, Math.round(Number(item.slowRatio) || 0)) +
                            '%"></span></div>'
                        : '') +
                    '</div>';

                var metrics;
                if (kind === 'slow') {
                    var persistent = item.slowPattern === 'persistent';
                    metrics = '<td class="mon-num mon-strong">' +
                        self.number(item.slowCount) + '</td>' +
                        '<td class="mon-num">' + (Number(item.slowRatio) || 0).toFixed(1) + '%</td>' +
                        '<td><span class="mon-pattern ' +
                        (persistent ? 'mon-pattern--persistent' : 'mon-pattern--occasional') + '">' +
                        (persistent ? t('长期慢', 'Persistent') : t('偶发慢', 'Occasional')) +
                        '</span></td>';
                } else {
                    metrics = '<td class="mon-num mon-strong">' +
                        self.number(item.errorCount) + '</td>' +
                        '<td class="mon-num">' + self.number(item.gatewayErrorCount) + '</td>';
                }

                return '<tr>' +
                    '<td>' + pathCell + '</td>' +
                    '<td>' + self.escape(item.clusterName || item.clusterId) + '</td>' +
                    metrics +
                    '<td class="mon-num">' + self.number(item.totalCount) + '</td>' +
                    '</tr>';
            }).join('');
        },

        renderPager: function (kind, result) {
            var pager = document.getElementById(kind + '-pager');
            if (!pager) return;
            var page = result.page || 1;
            var pageSize = result.pageSize || this._pageSize;
            var total = result.total || 0;
            var totalPages = result.totalPages || 0;
            var from = total ? (page - 1) * pageSize + 1 : 0;
            var to = Math.min(page * pageSize, total);

            var summaryText = total
                ? (isEn()
                    ? total.toLocaleString('en-US') + ' total · showing ' + from + '–' + to
                    : '共 ' + total.toLocaleString('zh-CN') + ' 条 · 显示 ' + from + '–' + to)
                : t('共 0 条', '0 total');

            var self = this;
            var buttons = [];
            buttons.push(this.pageButton(kind, page - 1, t('上一页', 'Prev'), page <= 1));

            var pages = [];
            for (var i = 1; i <= totalPages; i++) {
                if (i === 1 || i === totalPages || Math.abs(i - page) <= 1) pages.push(i);
            }
            var last = 0;
            pages.forEach(function (p) {
                if (last && p - last > 1) buttons.push('<span class="mon-sub">…</span>');
                buttons.push(self.pageButton(kind, p, String(p), false, p === page));
                last = p;
            });
            buttons.push(this.pageButton(kind, page + 1, t('下一页', 'Next'), page >= totalPages));

            var sizes = [10, 20, 50];
            var sizeOptions = sizes.map(function (size) {
                return '<option value="' + size + '"' +
                    (size === pageSize ? ' selected' : '') + '>' +
                    (isEn() ? size + ' / page' : '每页 ' + size + ' 条') + '</option>';
            }).join('');
            pager.innerHTML = '<span>' + summaryText + '</span>' +
                '<div class="mon-pager-right">' +
                    '<select class="mon-size-select" data-page-size="' + kind + '" ' +
                        'aria-label="' + this.escape(t('每页条数', 'Rows per page')) + '">' +
                        sizeOptions + '</select>' +
                    buttons.join('') + '</div>';
        },

        pageButton: function (kind, page, label, disabled, active) {
            return '<button type="button" class="mon-page-btn' + (active ? ' is-active' : '') +
                '" data-kind="' + kind + '" data-page="' + page + '"' +
                (disabled ? ' disabled' : '') + ' aria-label="' + this.escape(label) + '">' +
                this.escape(label) + '</button>';
        }
    };

    window.EndpointMonitorModule = EndpointMonitorModule;
})();
