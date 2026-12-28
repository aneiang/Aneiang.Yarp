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
        _activeTab: 'slow',
        _items: { slow: [], error: [] },
        _selected: { kind: null, index: -1 },

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.EndpointMonitorModule = this;

            var self = this;
            var windowEl = document.getElementById('monitor-window');
            var refreshBtn = document.getElementById('monitor-refresh');

            if (windowEl) windowEl.addEventListener('change', function () { self.reloadAll(); });
            if (refreshBtn) refreshBtn.addEventListener('click', function () { self.reloadAll(); });
            document.addEventListener('monitor:settings-loaded', function (e) {
                self._settings = e.detail;
                self.updateThresholdLabel();
            });

            document.querySelectorAll('[data-endpoint-tab]').forEach(function (tab) {
                tab.addEventListener('click', function () {
                    self.switchTab(this.getAttribute('data-endpoint-tab'));
                });
            });
            document.querySelectorAll('[data-switch-tab]').forEach(function (card) {
                var go = function () { self.switchTab(card.getAttribute('data-switch-tab')); };
                card.addEventListener('click', go);
                card.addEventListener('keydown', function (e) {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); go(); }
                });
            });
            var applyFilter = function () {
                self._state.error.page = 1;
                self._selected = { kind: null, index: -1 };
                self.renderDetail();
                self.loadPanel('error');
            };
            var typeEl = document.getElementById('error-endpoint-type');
            if (typeEl) typeEl.addEventListener('change', applyFilter);
            var applyBtn = document.getElementById('error-endpoint-apply');
            if (applyBtn) applyBtn.addEventListener('click', applyFilter);
            var qEl = document.getElementById('error-endpoint-q');
            if (qEl) qEl.addEventListener('keydown', function (e) {
                if (e.key === 'Enter') applyFilter();
            });
            var drawer = document.getElementById('endpoint-detail');
            var backdrop = document.getElementById('endpoint-detail-backdrop');
            if (drawer) drawer.addEventListener('click', function (e) {
                if (e.target.closest('[data-detail-close]')) self.closeDrawer();
            });
            if (backdrop) backdrop.addEventListener('click', function () { self.closeDrawer(); });
            document.addEventListener('keydown', function (e) {
                if (e.key === 'Escape' && !drawer.hidden) self.closeDrawer();
            });
            document.querySelectorAll('[data-endpoint-body]').forEach(function (body) {
                body.addEventListener('click', function (e) {
                    var row = e.target.closest('tr[data-endpoint-index]');
                    if (!row) return;
                    self.selectEndpoint(
                        row.getAttribute('data-endpoint-body'),
                        parseInt(row.getAttribute('data-endpoint-index'), 10)
                    );
                });
            });

            ['slow', 'error'].forEach(function (kind) {
                var pager = document.getElementById(kind + '-pager');
                if (!pager) return;
                pager.addEventListener('click', function (e) {
                    var btn = e.target.closest('button[data-page]');
                    if (!btn || btn.disabled) return;
                    var page = parseInt(btn.getAttribute('data-page'), 10);
                    if (!page || page === self._state[kind].page) return;
                    self._state[kind].page = page;
                    self._selected = { kind: null, index: -1 };
                    self.renderDetail();
                    self.loadPanel(kind);
                });
                pager.addEventListener('change', function (e) {
                    var select = e.target.closest('select[data-page-size]');
                    if (!select) return;
                    self._pageSize = parseInt(select.value, 10) || 10;
                    self.reloadAll();
                });
            });

            this.reloadAll();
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
            this._selected = { kind: null, index: -1 };
            this.renderDetail();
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
            var columnCount = 7;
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
            if (kind === 'error') {
                var typeEl = document.getElementById('error-endpoint-type');
                var qEl = document.getElementById('error-endpoint-q');
                if (typeEl && typeEl.value) params.errorType = typeEl.value;
                if (qEl && qEl.value.trim()) params.q = qEl.value.trim();
            }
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

        switchTab: function (kind) {
            if (kind !== 'slow' && kind !== 'error') return;
            this._activeTab = kind;
            document.querySelectorAll('[data-endpoint-tab]').forEach(function (tab) {
                var active = tab.getAttribute('data-endpoint-tab') === kind;
                tab.classList.toggle('is-active', active);
                tab.setAttribute('aria-selected', active ? 'true' : 'false');
            });
            document.querySelectorAll('[data-endpoint-view]').forEach(function (view) {
                var active = view.getAttribute('data-endpoint-view') === kind;
                view.classList.toggle('is-active', active);
                view.hidden = !active;
            });
            this.renderDetail();
        },

        selectEndpoint: function (kind, index) {
            // Clicking the selected row again collapses the detail card.
            if (this._selected.kind === kind && this._selected.index === index) {
                this._selected = { kind: null, index: -1 };
            } else {
                this._selected = { kind: kind, index: index };
                if (kind !== this._activeTab) this.switchTab(kind);
            }
            this.renderDetail();
        },

        closeDrawer: function () {
            this._selected = { kind: null, index: -1 };
            var drawer = document.getElementById('endpoint-detail');
            var backdrop = document.getElementById('endpoint-detail-backdrop');
            if (drawer) drawer.hidden = true;
            if (backdrop) backdrop.hidden = true;
            document.body.classList.remove('mon-drawer-open');
            document.querySelectorAll('[data-endpoint-index]').forEach(function (row) {
                row.classList.remove('is-selected');
            });
        },

        renderDetail: function () {
            var drawer = document.getElementById('endpoint-detail');
            var body = document.getElementById('endpoint-detail-body');
            var backdrop = document.getElementById('endpoint-detail-backdrop');
            if (!drawer || !body) return;
            var sel = this._selected;
            var item = sel.index >= 0 ? (this._items[sel.kind] || [])[sel.index] : null;
            if (!item) {
                this.closeDrawer();
                return;
            }
            document.querySelectorAll('[data-endpoint-index]').forEach(function (row) {
                var active = row.getAttribute('data-endpoint-body') === sel.kind &&
                    parseInt(row.getAttribute('data-endpoint-index'), 10) === sel.index;
                row.classList.toggle('is-selected', active);
            });
            body.innerHTML = this.buildDetail(item, sel.kind);
            drawer.hidden = false;
            if (backdrop) backdrop.hidden = false;
            document.body.classList.add('mon-drawer-open');
            var self = this;
            body.querySelectorAll('[data-detail-logs]').forEach(function (jump) {
                jump.addEventListener('click', function () {
                    self.openLogs(item, jump.getAttribute('data-log-error-type') || '');
                });
            });
            var archiveBtn = body.querySelector('[data-detail-archive]');
            if (archiveBtn) archiveBtn.addEventListener('click', function () { self.openArchive(item); });
            var close = drawer.querySelector('[data-detail-close]');
            if (close) close.focus();
        },

        buildDetail: function (item, kind) {
            var self = this;
            var routes = item.routeIds && item.routeIds.length
                ? item.routeIds.map(function (r) { return self.escape(r); }).join(', ')
                : '—';
            var metric = function (label, value, accent) {
                return '<div class="mon-detail-metric">' +
                    '<span class="mon-detail-metric-label">' + self.escape(label) + '</span>' +
                    '<span class="mon-detail-metric-value' + (accent ? ' is-' + accent : '') + '">' +
                    self.escape(value) + '</span></div>';
            };
            var errorRate = Number(item.totalCount) > 0
                ? (Number(item.errorCount) * 100 / Number(item.totalCount)).toFixed(1) + '%'
                : '0%';
            var metrics = [
                metric(t('调用次数', 'Calls'), self.number(item.totalCount)),
                metric(t('错误数', 'Errors'), self.number(item.errorCount), item.errorCount > 0 ? 'danger' : ''),
                metric(t('网关错误', 'Gateway errors'), self.number(item.gatewayErrorCount), item.gatewayErrorCount > 0 ? 'danger' : ''),
                metric(t('下游错误', 'Downstream errors'), self.number(item.downstreamErrorCount), item.downstreamErrorCount > 0 ? 'danger' : ''),
                metric(t('错误率', 'Error rate'), errorRate, item.errorCount > 0 ? 'danger' : ''),
                metric(t('慢请求数', 'Slow calls'), self.number(item.slowCount), item.slowCount > 0 ? 'warning' : ''),
                metric(t('慢请求占比', 'Slow %'), (Number(item.slowRatio) || 0).toFixed(1) + '%'),
                metric(t('平均延迟', 'Avg latency'), self.formatMs(item.avgLatencyMs)),
                metric(t('P50 延迟', 'P50 latency'), self.formatMs(item.p50LatencyMs)),
                metric(t('P95 延迟', 'P95 latency'), self.formatMs(item.p95LatencyMs), 'primary'),
                metric(t('P99 延迟', 'P99 latency'), self.formatMs(item.p99LatencyMs)),
            ].join('');

            var extra = '';
            if (kind === 'slow' && Number(item.activeBuckets) > 0) {
                extra = '<div class="mon-detail-line">' +
                    t('慢请求覆盖 ', 'Slow in ') +
                    '<strong>' + self.number(item.slowBuckets) + ' / ' +
                    self.number(item.activeBuckets) + '</strong>' +
                    t(' 个时间桶', ' time buckets') +
                    ' · ' + t('规律', 'Pattern') + '：' +
                    self.escape(item.slowPattern === 'persistent'
                        ? t('长期慢', 'Persistent') : t('偶发慢', 'Occasional')) +
                    '</div>';
            }

            return '<div class="mon-endpoint-detail-head">' +
                    '<div class="mon-detail-title" id="endpoint-detail-title">' +
                        '<span class="mon-method">' + self.escape(item.method) + '</span>' +
                        '<code>' + self.escape(item.path) + '</code>' +
                    '</div>' +
                    '<button type="button" class="mon-detail-close" data-detail-close ' +
                        'aria-label="' + self.escape(t('关闭', 'Close')) + '">' +
                        '<i class="bi bi-x-lg"></i></button>' +
                '</div>' +
                '<div class="mon-detail-meta">' +
                    '<span>' + t('服务', 'Service') + '：<strong>' +
                        self.escape(item.clusterName || item.clusterId) + '</strong></span>' +
                    '<span>' + t('路由', 'Routes') + '：<code>' + routes + '</code></span>' +
                '</div>' +
                '<div class="mon-detail-metrics">' + metrics + '</div>' +
                extra +
                '<div class="mon-detail-actions">' +
                    '<button type="button" class="mon-detail-logs" data-detail-logs>' +
                        '<i class="bi bi-list-ul"></i>' + t('查看该接口日志', 'View logs for this endpoint') +
                    '</button>' +
                    (Number(item.gatewayErrorCount) > 0
                        ? '<button type="button" class="mon-detail-logs" data-detail-logs data-log-error-type="gateway">' +
                          '<i class="bi bi-exclamation-octagon"></i>' + t('查看网关错误日志', 'Gateway error logs') + '</button>'
                        : '') +
                    (Number(item.downstreamErrorCount) > 0
                        ? '<button type="button" class="mon-detail-logs" data-detail-logs data-log-error-type="downstream">' +
                          '<i class="bi bi-arrow-down-right-circle"></i>' + t('查看下游错误日志', 'Downstream error logs') + '</button>'
                        : '') +
                    '<button type="button" class="mon-detail-logs" data-incident-correlation' +
                        (item.clusterId ? ' data-incident-cluster="' + self.escape(item.clusterId) + '"' : '') + '>' +
                        '<i class="bi bi-activity"></i>' + t('事故关联视图', 'Incident correlation') + '</button>' +
                    '<button type="button" class="mon-detail-logs" data-detail-archive>' +
                        '<i class="bi bi-archive"></i>' + t('归档此接口现场', 'Archive this endpoint') + '</button>' +
                '</div>';
        },

        openLogs: function (item, errorType) {
            var dashboard = window.__dashboard || {};
            var prefix = dashboard.routePrefix || 'apigateway';
            var minutes = parseInt(
                (document.getElementById('monitor-window') || {}).value || '60', 10
            );
            var end = new Date();
            var start = new Date(end.getTime() - minutes * 60000);
            var query = new URLSearchParams({
                clusterId: item.clusterId || '',
                startTime: this.toLocalInput(start),
                endTime: this.toLocalInput(end),
                focusLog: '1'
            });
            if (errorType) query.set('errorType', errorType);
            if (item.routeIds && item.routeIds.length) {
                query.set('routeId', item.routeIds[0]);
            } else {
                query.set('upstreamPath', item.path || '');
            }
            window.location.href = '/' + prefix + '/logs?' + query.toString();
        },

        openArchive: function (item) {
            var dashboard = window.__dashboard || {};
            var prefix = dashboard.routePrefix || 'apigateway';
            var minutes = parseInt(
                (document.getElementById('monitor-window') || {}).value || '60', 10
            );
            var end = new Date();
            var start = new Date(end.getTime() - minutes * 60000);
            var query = new URLSearchParams({
                clusterId: item.clusterId || '',
                method: item.method || '',
                path: item.path || '',
                startTime: this.toLocalInput(start),
                endTime: this.toLocalInput(end),
                pathScope: '1',
                create: '1'
            });
            window.location.href = '/' + prefix + '/archives?' + query.toString();
        },

        toLocalInput: function (date) {
            var pad = function (n) { return n < 10 ? '0' + n : String(n); };
            return date.getFullYear() + '-' + pad(date.getMonth() + 1) + '-' +
                pad(date.getDate()) + 'T' + pad(date.getHours()) + ':' +
                pad(date.getMinutes());
        },

        renderSummary: function (summary) {
            if (!summary) return;
            this.setText('kpi-slow-count', this.number(summary.slowCount));
            this.setText('kpi-error-count', this.number(summary.errorCount));
            this.setText('kpi-persistent-count', this.number(summary.persistentCount));
            this.setText('kpi-gateway-errors', this.number(summary.gatewayErrorCount));
            this.setText('slow-tab-count', this.number(summary.slowCount));
            this.setText('error-tab-count', this.number(summary.errorCount));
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
            this._items[kind] = items;
            if (!items.length) {
                body.innerHTML = '<tr><td colspan="7" class="mon-empty"><i class="bi bi-inbox"></i>' +
                    t('当前范围没有符合条件的接口', 'No endpoints match this window.') + '</td></tr>';
                return;
            }

            var self = this;
            body.innerHTML = items.map(function (item, index) {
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
                        '<td class="mon-num">' + self.number(item.gatewayErrorCount) + '</td>' +
                        '<td class="mon-num">' + self.number(item.downstreamErrorCount) + '</td>';
                }

                // D2 minute-bucket aggregates: show P95 prominently, keep P50/P99 nearby.
                metrics += '<td class="mon-num mon-quantile">' +
                    '<span class="mon-quantile-main">P95 ' + self.formatMs(item.p95LatencyMs) + '</span>' +
                    '<span class="mon-quantile-sub">P50 ' + self.formatMs(item.p50LatencyMs) +
                        ' · P99 ' + self.formatMs(item.p99LatencyMs) + '</span>' +
                    '</td>';

                var selected = self._selected.kind === kind &&
                    self._selected.index === index;
                return '<tr data-endpoint-body="' + kind + '" data-endpoint-index="' +
                    index + '"' + (selected ? ' class="is-selected"' : '') + '>' +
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
