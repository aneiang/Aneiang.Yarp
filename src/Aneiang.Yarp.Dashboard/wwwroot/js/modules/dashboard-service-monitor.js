/**
 * Service monitor: paged cluster availability with a clickable offline timeline.
 * Clicking an offline bucket opens the log page filtered to that service and time.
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

    var ServiceMonitorModule = {
        initialized: false,
        _pageSize: 10,
        _state: { page: 1, total: 0 },
        _services: [],
        _settings: null,
        _loading: false,

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.ServiceMonitorModule = this;
            var self = this;

            var refreshBtn = document.getElementById('service-monitor-refresh');
            if (refreshBtn) refreshBtn.addEventListener('click', function () { self.load(); });

            var reload = function () { self._state.page = 1; self.load(); };
            var hoursEl = document.getElementById('service-hours');
            var bucketEl = document.getElementById('service-bucket');
            if (hoursEl) hoursEl.addEventListener('change', reload);
            if (bucketEl) bucketEl.addEventListener('change', reload);

            var pager = document.getElementById('service-pager');
            if (pager) pager.addEventListener('click', function (e) {
                var btn = e.target.closest('button[data-page]');
                if (!btn || btn.disabled) return;
                var page = parseInt(btn.getAttribute('data-page'), 10);
                if (!page || page === self._state.page) return;
                self._state.page = page;
                self.load();
            });
            if (pager) pager.addEventListener('change', function (e) {
                var select = e.target.closest('select[data-page-size]');
                if (!select) return;
                self._pageSize = parseInt(select.value, 10) || 10;
                self._state.page = 1;
                self.load();
            });

            this.load();
        },

        load: async function () {
            if (this._loading) return;
            this._loading = true;
            var body = document.getElementById('service-monitor-body');
            if (body) {
                body.innerHTML = '<tr><td colspan="5" class="mon-empty">' +
                    t('加载中...', 'Loading...') + '</td></tr>';
            }
            var btn = document.getElementById('service-monitor-refresh');
            if (btn) btn.classList.add('is-spinning');

            try {
                var settings = await window.DashboardApi.get('/api/monitor/settings') || {};
                var hoursEl = document.getElementById('service-hours');
                var bucketEl = document.getElementById('service-bucket');
                var request = {
                    page: this._state.page,
                    pageSize: this._pageSize
                };
                if (hoursEl && hoursEl.value) request.hours = parseInt(hoursEl.value, 10);
                if (bucketEl && bucketEl.value) request.bucketMinutes = parseInt(bucketEl.value, 10);
                var result = await window.DashboardApi.get('/api/monitor/services', request) || {};
                if (result.hours) {
                    this._settings = Object.assign({}, settings, {
                        timelineHours: result.hours,
                        bucketMinutes: result.bucketMinutes,
                        offline502Threshold: result.offline502Threshold
                    });
                    settings = this._settings;
                }
                var totalPages = result.totalPages || 0;
                if (totalPages > 0 && this._state.page > totalPages) {
                    this._state.page = totalPages;
                    await this.load();
                    return;
                }

                this._settings = settings;
                this._services = result.items || [];
                this._state.total = result.total || 0;
                this.renderSummary(result.summary);
                this.updateMeta(settings);
                this.renderBody(this._services, settings);
                this.renderPager(result);

                var hint = document.getElementById('service-monitor-hint');
                if (hint) hint.style.display = this._state.total ? 'none' : 'block';
            } catch (e) {
                console.error('[ServiceMonitor] load failed:', e);
                if (body) {
                    body.innerHTML = '<tr><td colspan="5" class="mon-empty">' +
                        t('加载失败，请稍后重试', 'Load failed. Try again.') + '</td></tr>';
                }
            } finally {
                this._loading = false;
                if (btn) btn.classList.remove('is-spinning');
            }
        },

        renderSummary: function (summary) {
            if (!summary) return;
            this.setText('kpi-service-total', summary.total);
            this.setText('kpi-service-online', summary.online);
            this.setText('kpi-service-offline', summary.offline);
            this.setText('kpi-service-segments', summary.offlineSegments);
        },

        setText: function (id, value) {
            var el = document.getElementById(id);
            if (el) el.textContent = (Number(value) || 0).toLocaleString(
                isEn() ? 'en-US' : 'zh-CN'
            );
        },

        updateMeta: function (settings) {
            var subtitle = document.getElementById('service-monitor-subtitle');
            var threshold = settings.offline502Threshold || 3;
            var bucket = settings.bucketMinutes || 5;
            if (subtitle) {
                subtitle.textContent = isEn()
                    ? 'A bucket is offline when it reaches ' + threshold +
                      ' gateway errors (502/504 or forwarder failure); bucket size is ' + bucket + ' minutes.'
                    : '一个时间桶内出现 ' + threshold + ' 次网关错误（502/504 或转发失败/超时）即判定离线，时间桶粒度为 ' +
                      bucket + ' 分钟。';
            }
            var title = document.getElementById('service-timeline-title');
            var hours = settings.timelineHours || 12;
            if (title) {
                title.textContent = isEn()
                    ? 'Availability · last ' + hours + ' hours'
                    : '近 ' + hours + ' 小时可用性';
            }
        },

        escape: function (value) {
            return String(value == null ? '' : value)
                .replace(/&/g, '&amp;').replace(/</g, '&lt;')
                .replace(/>/g, '&gt;').replace(/"/g, '&quot;')
                .replace(/'/g, '&#39;');
        },

        fmtTime: function (value) {
            if (!value) return '—';
            var d = new Date(value);
            return isNaN(d.getTime())
                ? String(value)
                : d.toLocaleString(isEn() ? 'en-US' : 'zh-CN', { hour12: false });
        },

        statusLabel: function (status) {
            if (status === 'offline') return t('离线', 'Offline');
            if (status === 'online') return t('在线', 'Online');
            return t('未知', 'Unknown');
        },

        renderBody: function (services, settings) {
            var body = document.getElementById('service-monitor-body');
            if (!body) return;
            if (!services.length) {
                body.innerHTML = '<tr><td colspan="5" class="mon-empty"><i class="bi bi-inbox"></i>' +
                    t('当前范围没有服务', 'No services in this window.') + '</td></tr>';
                return;
            }

            var self = this;
            var hours = settings.timelineHours || 12;
            body.innerHTML = services.map(function (service, index) {
                var badgeClass = service.status === 'offline'
                    ? 'mon-status--offline'
                    : service.status === 'online' ? 'mon-status--online' : 'mon-status--unknown';
                var badge = '<span class="mon-status ' + badgeClass + '">' +
                    self.statusLabel(service.status) + '</span>';
                var lastOffline = service.lastOfflineStart
                    ? '<button type="button" class="btn btn-link btn-sm p-0 log-jump" ' +
                      'data-index="' + index + '">' +
                      self.escape(self.fmtTime(service.lastOfflineStart)) + '</button>'
                    : '—';

                return '<tr>' +
                    '<td><div class="mon-path">' +
                        '<span class="mon-strong">' + self.escape(service.clusterName) + '</span>' +
                        '<div class="mon-sub">' + self.escape(service.clusterId) + '</div>' +
                    '</div></td>' +
                    '<td>' + badge + '</td>' +
                    '<td class="mon-num">' + (Number(service.endpointCount) || 0) + '</td>' +
                    '<td>' + lastOffline + '</td>' +
                    '<td>' + self.buildStrip(service, index, hours) + '</td>' +
                    '</tr>' +
                    '<tr class="mon-detail-row" data-index="' + index + '">' +
                        '<td colspan="5">' + self.buildDetail(service, index, hours) + '</td>' +
                    '</tr>';
            }).join('');

            this.bindEvents(body, services);
        },

        bindEvents: function (body, services) {
            var self = this;
            var openFromAttribute = function (el) {
                var service = services[parseInt(el.getAttribute('data-service-index'), 10)];
                var start = el.getAttribute('data-log-start');
                if (service && start) self.openLogs(service, start);
            };
            body.querySelectorAll('[data-log-start][data-service-index]').forEach(function (el) {
                el.addEventListener('click', function () { openFromAttribute(this); });
            });
            body.querySelectorAll('.log-jump').forEach(function (link) {
                link.addEventListener('click', function () {
                    var service = services[parseInt(this.getAttribute('data-index'), 10)];
                    if (service && service.lastOfflineStart) {
                        self.openLogs(service, service.lastOfflineStart);
                    }
                });
            });
            body.querySelectorAll('[data-archive-service][data-service-index]').forEach(function (button) {
                button.addEventListener('click', function () {
                    var service = services[parseInt(this.getAttribute('data-service-index'), 10)];
                    if (service) self.openArchive(service);
                });
            });
            body.querySelectorAll('[data-detail-toggle]').forEach(function (button) {
                button.addEventListener('click', function () {
                    var detail = this.closest('.mon-offline-detail');
                    var list = detail && detail.querySelector('.mon-detail-list');
                    if (!list) return;
                    var expanded = list.classList.toggle('is-expanded');
                    this.textContent = expanded
                        ? this.getAttribute('data-label-less')
                        : this.getAttribute('data-label-more');
                });
            });
        },

        buildStrip: function (service, index, hours) {
            var points = service.timeline || [];
            if (!points.length) {
                return '<div class="mon-sub">' + t('暂无请求', 'No traffic') + '</div>';
            }
            var self = this;
            var cells = points.map(function (p) {
                var cls = p.status === 2 ? 'mon-strip-cell--offline'
                    : p.status === 1 ? 'mon-strip-cell--online' : '';
                var title = self.fmtTime(p.time) + ' | ' + t('网关错误', 'gateway errors') + ' ' +
                    (Number(p.gatewayErrors) || 0) + ' / ' + t('请求', 'requests') + ' ' +
                    (Number(p.requests) || 0);
                var clickable = p.status === 2
                    ? ' data-log-start="' + self.escape(p.time) +
                      '" data-service-index="' + index + '" role="button" tabindex="0"'
                    : '';
                return '<span class="mon-strip-cell ' + cls + '" title="' +
                    self.escape(title) + '"' + clickable + '></span>';
            }).join('');

            var axis = isEn()
                ? [hours + 'h', Math.round(hours * 3 / 4) + 'h',
                   Math.round(hours / 2) + 'h', Math.round(hours / 4) + 'h', 'Now']
                : [hours + ' 小时前', Math.round(hours * 3 / 4) + ' 小时前',
                   Math.round(hours / 2) + ' 小时前', Math.round(hours / 4) + ' 小时前', '现在'];
            return '<div class="mon-strip" style="grid-template-columns:repeat(' +
                points.length + ',minmax(1px,1fr))">' + cells + '</div>' +
                '<div class="mon-axis"><span>' + axis.join('</span><span>') + '</span></div>';
        },

        buildDetail: function (service, index, hours) {
            var segments = service.offlineSegments || [];
            var total = Number(service.offlineSegmentTotal) || segments.length;
            var title = isEn()
                ? 'Offline periods (click the start time to view logs)'
                : '离线明细（点击开始时间看日志）';
            var html = '<div class="mon-offline-detail">' +
                '<div class="mon-offline-detail-title d-flex align-items-center gap-2">' +
                    '<span>' + title + '</span>' +
                    '<button type="button" class="btn btn-sm btn-outline-secondary" data-incident-correlation data-incident-cluster="' + self.escape(service.clusterId || '') + '" data-incident-error="gateway">' +
                        '<i class="bi bi-activity me-1"></i>' + t('事故关联视图', 'Incident correlation') +
                    '</button>' +
                    '<button type="button" class="btn btn-sm btn-outline-secondary" data-archive-service data-service-index="' + index + '">' +
                        '<i class="bi bi-archive me-1"></i>' + t('归档该服务现场', 'Archive this service') +
                    '</button>' +
                '</div>';
            if (!segments.length) {
                html += '<div class="mon-offline-detail-empty">' +
                    (isEn()
                        ? 'No offline period in the last ' + hours + ' hours.'
                        : '近 ' + hours + ' 小时内没有离线记录。') +
                    '</div>';
                return html + '</div>';
            }

            var self = this;
            var collapsedCount = 3;
            var segmentHtml = function (s, extra) {
                return '<button type="button" class="mon-seg' +
                    (extra ? ' mon-seg--extra' : '') + '" data-log-start="' +
                    self.escape(s.start) + '" data-service-index="' + index + '">' +
                    self.escape(self.fmtTime(s.start)) + ' → ' +
                    self.escape(self.fmtTime(s.end)) + ' · ' + t('网关错误', 'gateway errors') + ' ' +
                    (Number(s.max502) || 0) + '</button>';
            };
            html += '<div class="mon-detail-list">' +
                segments.map(function (s, i) {
                    return segmentHtml(s, i >= collapsedCount);
                }).join('') + '</div>';

            // The API caps the list at 50; tell the user when there were more.
            if (total > segments.length) {
                html += '<div class="mon-offline-detail-note">' +
                    (isEn()
                        ? 'Showing the latest ' + segments.length + ' of ' + total + ' periods.'
                        : '共 ' + total + ' 段，仅显示最近 ' + segments.length + ' 段。') +
                    '</div>';
            }
            if (segments.length > collapsedCount) {
                var hidden = segments.length - collapsedCount;
                var more = isEn() ? 'Show ' + hidden + ' more' : '展开其余 ' + hidden + ' 段';
                var less = isEn() ? 'Collapse' : '收起';
                html += '<button type="button" class="mon-detail-toggle" ' +
                    'data-detail-toggle="' + index + '" data-label-more="' +
                    self.escape(more) + '" data-label-less="' + self.escape(less) + '">' +
                    self.escape(more) + '</button>';
            }
            return html + '</div>';
        },

        renderPager: function (result) {
            var pager = document.getElementById('service-pager');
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

            var buttons = [this.pageButton(page - 1, t('上一页', 'Prev'), page <= 1)];
            var pages = [];
            for (var i = 1; i <= totalPages; i++) {
                if (i === 1 || i === totalPages || Math.abs(i - page) <= 1) pages.push(i);
            }
            var last = 0;
            var self = this;
            pages.forEach(function (p) {
                if (last && p - last > 1) buttons.push('<span class="mon-sub">…</span>');
                buttons.push(self.pageButton(p, String(p), false, p === page));
                last = p;
            });
            buttons.push(this.pageButton(page + 1, t('下一页', 'Next'), page >= totalPages));

            var sizes = [10, 20, 50];
            var sizeOptions = sizes.map(function (size) {
                return '<option value="' + size + '"' +
                    (size === pageSize ? ' selected' : '') + '>' +
                    (isEn() ? size + ' / page' : '每页 ' + size + ' 条') + '</option>';
            }).join('');
            pager.innerHTML = '<span>' + summaryText + '</span>' +
                '<div class="mon-pager-right">' +
                    '<select class="mon-size-select" data-page-size="service" ' +
                        'aria-label="' + this.escape(t('每页条数', 'Rows per page')) + '">' +
                        sizeOptions + '</select>' +
                    buttons.join('') + '</div>';
        },

        pageButton: function (page, label, disabled, active) {
            return '<button type="button" class="mon-page-btn' + (active ? ' is-active' : '') +
                '" data-page="' + page + '"' + (disabled ? ' disabled' : '') +
                ' aria-label="' + this.escape(label) + '">' + this.escape(label) + '</button>';
        },

        openArchive: function (service) {
            var dashboard = window.__dashboard || {};
            var prefix = dashboard.routePrefix || 'apigateway';
            var hours = parseInt((document.getElementById('service-hours') || {}).value || '12', 10);
            var end = new Date();
            var start = new Date(end.getTime() - hours * 3600000);
            var pad = function (n) { return n < 10 ? '0' + n : String(n); };
            var toLocal = function (date) {
                return date.getFullYear() + '-' + pad(date.getMonth() + 1) + '-' +
                    pad(date.getDate()) + 'T' + pad(date.getHours()) + ':' + pad(date.getMinutes());
            };
            var query = new URLSearchParams({
                clusterId: service.clusterId || '',
                startTime: toLocal(start),
                endTime: toLocal(end),
                create: '1'
            });
            window.location.href = '/' + prefix + '/archives?' + query.toString();
        },

        openLogs: function (service, startTime) {
            var dashboard = window.__dashboard || {};
            var prefix = dashboard.routePrefix || 'apigateway';
            var start = new Date(new Date(startTime).getTime() - 5 * 60000);
            var end = new Date(new Date(startTime).getTime() + 10 * 60000);
            var toLocalInput = function (date) {
                var pad = function (n) { return n < 10 ? '0' + n : String(n); };
                return date.getFullYear() + '-' + pad(date.getMonth() + 1) + '-' +
                    pad(date.getDate()) + 'T' + pad(date.getHours()) + ':' +
                    pad(date.getMinutes());
            };
            var query = new URLSearchParams({
                clusterId: service.clusterId,
                startTime: toLocalInput(start),
                endTime: toLocalInput(end),
                errorType: 'gateway',
                focusLog: '1'
            });
            window.location.href = '/' + prefix + '/logs?' + query.toString();
        }
    };

    window.ServiceMonitorModule = ServiceMonitorModule;
})();
