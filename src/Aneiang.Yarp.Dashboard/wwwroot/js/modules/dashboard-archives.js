/**
 * Troubleshooting archives: capture a filter + server snapshot + notes, review/recheck
 * later independent from log retention, and export a Markdown/JSON report.
 */
(function () {
    'use strict';

    var isEn = function () {
        var locale = document.documentElement.lang;
        if (window.DashboardI18n && window.DashboardI18n.getLocale) locale = window.DashboardI18n.getLocale();
        return locale === 'en-US';
    };
    var t = function (zh, en) { return isEn() ? en : zh; };

    var ArchiveModule = {
        initialized: false,
        _items: [],
        _selectedId: null,
        _detail: null,
        _pathIsScope: false,

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.ArchiveModule = this;
            var self = this;

            var bind = function (id, event, handler) {
                var el = document.getElementById(id);
                if (el) el.addEventListener(event, handler);
            };
            bind('arch-search-btn', 'click', function () { self.load(); });
            bind('arch-keyword', 'keydown', function (e) { if (e.key === 'Enter') self.load(); });
            bind('arch-status-filter', 'change', function () { self.load(); });
            bind('arch-new-btn', 'click', function () { self.openForm({}); });
            bind('arch-form-close', 'click', function () { self.closeForm(); });
            bind('arch-form-cancel', 'click', function () { self.closeForm(); });
            bind('arch-form-submit', 'click', function () { self.submitForm(); });
            bind('arch-filter-window', 'change', function () {
                if (this.value) {
                    self.setText('arch-filter-start', '');
                    self.setText('arch-filter-end', '');
                }
            });
            bind('arch-list', 'click', function (e) {
                var target = e.target.closest('[data-arch-action]');
                if (!target) return;
                var id = parseInt(target.getAttribute('data-arch-id'), 10);
                var action = target.getAttribute('data-arch-action');
                if (action === 'open') self.openDetail(id);
                else if (action === 'delete') self.remove(id);
                else if (action === 'recheck') self.recheck(id);
                else if (action === 'export-md') self.export(id, 'markdown');
                else if (action === 'export-json') self.export(id, 'json');
            });
            bind('arch-detail', 'click', function (e) {
                var target = e.target.closest('[data-arch-detail-action]');
                if (!target) return;
                var action = target.getAttribute('data-arch-detail-action');
                if (action === 'close') { self._selectedId = null; self._detail = null; self.renderDetail(); }
                else if (action === 'save') self.saveDetail();
                else if (action === 'recheck') self.recheck(self._selectedId);
                else if (action === 'delete') self.remove(self._selectedId);
                else if (action === 'export-md') self.export(self._selectedId, 'markdown');
                else if (action === 'export-json') self.export(self._selectedId, 'json');
                else if (action === 'open-log') {
                    var traceId = target.getAttribute('data-trace-id');
                    self.openLog(traceId);
                }
            });

            this.prefillFromUrl();
            this.load();
        },

        setText: function (id, value) {
            var el = document.getElementById(id);
            if (el) el.value = value;
        },

        val: function (id) {
            var el = document.getElementById(id);
            return el ? el.value.trim() : '';
        },

        toLocalInput: function (date) {
            var pad = function (n) { return n < 10 ? '0' + n : String(n); };
            return date.getFullYear() + '-' + pad(date.getMonth() + 1) + '-' +
                pad(date.getDate()) + 'T' + pad(date.getHours()) + ':' + pad(date.getMinutes());
        },

        prefillFromUrl: function () {
            var params = new URLSearchParams(window.location.search);
            var hasFilter = ['clusterId', 'routeId', 'upstreamPath', 'startTime', 'endTime',
                'windowHours', 'statusCode', 'errorType', 'traceId', 'keyword', 'method', 'path']
                .some(function (k) { return params.has(k); });
            if (!params.has('create') && !hasFilter) return;

            // A monitor endpoint path is a normalized template (e.g. /api/orders/{id}), not an
            // exact upstream path, so keep it as archive scope instead of a log filter.
            this._pathIsScope = params.get('pathScope') === '1';
            this.openForm({
                clusterId: params.get('clusterId') || '',
                routeId: params.get('routeId') || '',
                path: params.get('upstreamPath') || params.get('path') || '',
                method: params.get('method') || '',
                errorType: params.get('errorType') || '',
                statusCode: params.get('statusCode') || '',
                keyword: params.get('keyword') || '',
                traceId: params.get('traceId') || '',
                windowHours: params.get('windowHours') || '',
                startTime: params.get('startTime') || '',
                endTime: params.get('endTime') || ''
            });
        },

        openForm: function (prefill) {
            var form = document.getElementById('arch-form');
            if (!form) return;
            form.style.display = '';
            var p = prefill || {};
            this.setText('arch-filter-cluster', p.clusterId || '');
            this.setText('arch-filter-route', p.routeId || '');
            this.setText('arch-filter-path', p.path || '');
            this.setText('arch-filter-method', p.method || '');
            this.setText('arch-filter-status', p.statusCode || '');
            this.setText('arch-filter-keyword', p.keyword || '');
            this.setText('arch-filter-trace', p.traceId || '');
            this.setText('arch-filter-start', p.startTime || '');
            this.setText('arch-filter-end', p.endTime || '');
            var errorEl = document.getElementById('arch-filter-error-type');
            if (errorEl) errorEl.value = p.errorType || '';
            var windowEl = document.getElementById('arch-filter-window');
            if (windowEl) {
                if (p.startTime || p.endTime) windowEl.value = '';
                else if (p.windowHours) windowEl.value = p.windowHours;
                else if (!windowEl.value) windowEl.value = '24';
                if (!windowEl.value) windowEl.value = '';
            }
            var titleEl = document.getElementById('arch-title');
            if (titleEl && !titleEl.value) {
                var scope = p.path || p.clusterId || '';
                titleEl.value = scope
                    ? (isEn() ? 'Scene: ' : '排障现场：') + scope + ' · ' + new Date().toLocaleString()
                    : '';
            }
            var note = document.getElementById('arch-form-title');
            if (note) {
                note.textContent = p.traceId
                    ? t('从日志归档当前请求现场', 'Archive request scene from logs')
                    : t('新建排障归档', 'New troubleshooting archive');
            }
            form.scrollIntoView({ behavior: 'smooth', block: 'start' });
        },

        closeForm: function () {
            var form = document.getElementById('arch-form');
            if (form) form.style.display = 'none';
        },

        buildFilter: function () {
            var filter = { page: 1, pageSize: 50 };
            var cluster = this.val('arch-filter-cluster');
            if (cluster) filter.clusterId = cluster;
            var route = this.val('arch-filter-route');
            if (route) filter.routeId = route;
            var path = this.val('arch-filter-path');
            if (path && !this._pathIsScope) filter.upstreamPath = path;
            var errorType = this.val('arch-filter-error-type');
            if (errorType) filter.errorType = errorType;
            var status = parseInt(this.val('arch-filter-status'), 10);
            if (status > 0) filter.statusCode = status;
            var keyword = this.val('arch-filter-keyword');
            if (keyword) filter.keyword = keyword;
            var traceId = this.val('arch-filter-trace');
            if (traceId) filter.traceId = traceId;
            var start = this.val('arch-filter-start');
            var end = this.val('arch-filter-end');
            if (start) filter.startTime = start;
            if (end) filter.endTime = end;
            if (!start && !end) {
                var win = parseInt(this.val('arch-filter-window'), 10);
                if (win > 0) filter.windowHours = win;
            }
            return filter;
        },

        submitForm: async function () {
            var title = this.val('arch-title');
            if (!title) {
                this.toast(t('请填写标题', 'Title is required'), true);
                return;
            }
            var payload = {
                title: title,
                severity: this.val('arch-severity') || 'medium',
                status: this.val('arch-status') || 'open',
                rootCause: this.val('arch-root-cause'),
                notes: this.val('arch-notes'),
                clusterId: this.val('arch-filter-cluster') || null,
                routeId: this.val('arch-filter-route') || null,
                method: this.val('arch-filter-method') || null,
                path: this.val('arch-filter-path') || null,
                filter: this.buildFilter()
            };
            try {
                var created = await window.DashboardApi.endpoints.createArchive(payload);
                this.toast(t('已归档并保存快照', 'Archived with snapshot'));
                this.closeForm();
                await this.load();
                if (created && created.id) await this.openDetail(created.id);
            } catch (e) {
                this.toast(e.message || t('归档失败', 'Archive failed'), true);
            }
        },

        load: async function () {
            var list = document.getElementById('arch-list');
            if (list) list.innerHTML = '<div class="arch-empty">' + t('加载中...', 'Loading...') + '</div>';
            try {
                var params = {};
                var keyword = this.val('arch-keyword');
                if (keyword) params.keyword = keyword;
                var status = this.val('arch-status-filter');
                if (status) params.status = status;
                var items = await window.DashboardApi.endpoints.getArchives(params) || [];
                this._items = items;
                this.renderList(items);
                if (this._selectedId) await this.openDetail(this._selectedId, true);
            } catch (e) {
                if (list) {
                    list.innerHTML = '<div class="arch-empty">' +
                        this.escape(e.message || t('加载失败', 'Load failed')) + '</div>';
                }
            }
        },

        sevLabel: function (sev) {
            return sev === 'high' ? t('高', 'High') : sev === 'low' ? t('低', 'Low') : t('中', 'Medium');
        },

        statusLabel: function (status) {
            return status === 'investigating' ? t('排查中', 'Investigating')
                : status === 'resolved' ? t('已解决', 'Resolved') : t('待处理', 'Open');
        },

        fmtTime: function (value) {
            if (!value) return '—';
            var d = new Date(value);
            return isNaN(d.getTime()) ? String(value) : d.toLocaleString(isEn() ? 'en-US' : 'zh-CN', { hour12: false });
        },

        renderList: function (items) {
            var list = document.getElementById('arch-list');
            if (!list) return;
            if (!items.length) {
                list.innerHTML = '<div class="arch-empty"><i class="bi bi-archive me-1"></i>' +
                    t('暂无归档。可在日志页点击“归档现场”，或从接口/服务监控进入。', 'No archives yet. Use "Archive scene" on the logs page or drill in from monitor pages.') +
                    '</div>';
                return;
            }
            var self = this;
            list.innerHTML = items.map(function (a) {
                var snap = a.snapshot || {};
                var scope = [a.clusterId, (a.method ? a.method + ' ' : '') + (a.path || '')]
                    .filter(function (x) { return !!x; }).join(' · ');
                return '<div class="arch-card">' +
                    '<div class="arch-card-head">' +
                        '<span class="arch-sev arch-sev--' + self.escape(a.severity || 'medium') + '">' +
                            self.sevLabel(a.severity) + '</span>' +
                        '<span class="arch-status arch-status--' + self.escape(a.status || 'open') + '">' +
                            self.statusLabel(a.status) + '</span>' +
                        '<span class="arch-title" data-arch-action="open" data-arch-id="' + a.id + '">' +
                            self.escape(a.title) + '</span>' +
                        '<div class="arch-actions">' +
                            '<button class="btn btn-sm btn-outline-secondary" data-arch-action="recheck" data-arch-id="' + a.id + '" title="' + self.escape(t('按同一条件重新统计', 'Re-run the same filter')) + '"><i class="bi bi-arrow-repeat"></i></button>' +
                            '<button class="btn btn-sm btn-outline-secondary" data-arch-action="export-md" data-arch-id="' + a.id + '" title="Markdown"><i class="bi bi-file-earmark-text"></i></button>' +
                            '<button class="btn btn-sm btn-outline-danger" data-arch-action="delete" data-arch-id="' + a.id + '" title="' + self.escape(t('删除', 'Delete')) + '"><i class="bi bi-trash"></i></button>' +
                        '</div>' +
                    '</div>' +
                    '<div class="arch-counts">' +
                        '<span class="arch-chip">' + t('命中 ', 'Requests ') + self.number(snap.totalCount) + '</span>' +
                        '<span class="arch-chip arch-chip--danger">' + t('错误 ', 'Errors ') + self.number(snap.errorCount) + '</span>' +
                        '<span class="arch-chip arch-chip--warning">' + t('网关 ', 'Gateway ') + self.number(snap.gatewayErrorCount) + '</span>' +
                        '<span class="arch-chip">' + t('下游 ', 'Downstream ') + self.number(snap.downstreamErrorCount) + '</span>' +
                    '</div>' +
                    '<div class="arch-meta">' +
                        (scope ? '<span><i class="bi bi-diagram-3 me-1"></i>' + self.escape(scope) + '</span>' : '') +
                        '<span><i class="bi bi-person me-1"></i>' + self.escape(a.createdBy || '—') + '</span>' +
                        '<span><i class="bi bi-clock me-1"></i>' + self.fmtTime(a.createdAt) + '</span>' +
                        (a.recheckedAt ? '<span><i class="bi bi-arrow-repeat me-1"></i>' + t('复查于 ', 'Rechecked ') + self.fmtTime(a.recheckedAt) + '</span>' : '') +
                    '</div>' +
                '</div>';
            }).join('');
        },

        openDetail: async function (id, silent) {
            if (!id) return;
            this._selectedId = id;
            try {
                var detail = await window.DashboardApi.endpoints.getArchive(id);
                this._detail = detail;
                this.renderDetail();
                if (!silent) {
                    var el = document.getElementById('arch-detail');
                    if (el) el.scrollIntoView({ behavior: 'smooth', block: 'start' });
                }
            } catch (e) {
                this.toast(e.message || t('加载失败', 'Load failed'), true);
            }
        },

        renderDetail: function () {
            var host = document.getElementById('arch-detail');
            if (!host) return;
            var a = this._detail;
            if (!a || !this._selectedId) { host.innerHTML = ''; return; }
            var self = this;
            var snap = a.snapshot || {};
            var recheck = a.recheck || null;

            var snapshotHtml = function (s, title) {
                if (!s) return '';
                var statusRows = Object.keys(s.statusCodes || {}).map(function (code) {
                    return '<span class="arch-chip">' + self.escape(code) + ' × ' + self.number(s.statusCodes[code]) + '</span>';
                }).join('');
                var endpoints = (s.topEndpoints || []).map(function (e) {
                    return '<tr><td>' + self.escape(e.method) + '</td><td><code>' + self.escape(e.path) + '</code></td>' +
                        '<td class="num">' + self.number(e.count) + '</td><td class="num">' + self.number(e.errorCount) + '</td></tr>';
                }).join('');
                var samples = (s.samples || []).map(function (x) {
                    return '<tr>' +
                        '<td>' + self.fmtTime(x.timestamp) + '</td>' +
                        '<td>' + self.escape(x.statusCode) + '</td>' +
                        '<td>' + self.escape(x.method) + ' <code>' + self.escape(x.path) + '</code></td>' +
                        '<td class="num">' + (x.elapsedMs != null ? Math.round(x.elapsedMs) + ' ms' : '—') + '</td>' +
                        '<td>' + self.escape(x.gatewayError || '—') + '</td>' +
                        '<td><a class="arch-sample-link" data-arch-detail-action="open-log" data-trace-id="' + self.escape(x.traceId || '') + '">' + self.escape(x.traceId || '—') + '</a>' +
                        (x.traceId ? ' <button type="button" class="btn btn-sm btn-link p-0 ms-1" data-incident-trace="' + self.escape(x.traceId) + '" title="' + t('事故视图', 'Incident view') + '"><i class="bi bi-activity"></i></button>' : '') + '</td>' +
                    '</tr>';
                }).join('');
                return '<div class="arch-section-title">' + title + '</div>' +
                    '<div class="arch-counts">' +
                        '<span class="arch-chip">' + t('命中 ', 'Requests ') + self.number(s.totalCount) + '</span>' +
                        '<span class="arch-chip arch-chip--danger">' + t('错误 ', 'Errors ') + self.number(s.errorCount) + '</span>' +
                        '<span class="arch-chip arch-chip--warning">' + t('网关错误 ', 'Gateway errors ') + self.number(s.gatewayErrorCount) + '</span>' +
                        '<span class="arch-chip">' + t('下游错误 ', 'Downstream errors ') + self.number(s.downstreamErrorCount) + '</span>' +
                        '<span class="arch-chip">' + t('快照时间 ', 'Captured ') + self.fmtTime(s.capturedAt) + '</span>' +
                    '</div>' +
                    (statusRows ? '<div class="arch-counts">' + statusRows + '</div>' : '') +
                    (endpoints ? '<div class="arch-section-title">' + t('高频接口', 'Top endpoints') + '</div>' +
                        '<table><thead><tr><th>' + t('方法', 'Method') + '</th><th>' + t('路径', 'Path') + '</th><th class="num">' + t('调用', 'Calls') + '</th><th class="num">' + t('错误', 'Errors') + '</th></tr></thead><tbody>' + endpoints + '</tbody></table>' : '') +
                    (samples ? '<div class="arch-section-title">' + t('代表请求（点击 TraceId 回到日志；若日志已过期则无结果）', 'Representative requests (click TraceId to open logs; empty if expired)') + '</div>' +
                        '<table><thead><tr><th>' + t('时间', 'Time') + '</th><th>' + t('状态', 'Status') + '</th><th>' + t('请求', 'Request') + '</th><th class="num">' + t('耗时', 'Elapsed') + '</th><th>' + t('网关错误', 'Gateway error') + '</th><th>TraceId</th></tr></thead><tbody>' + samples + '</tbody></table>' : '');
            };

            host.innerHTML = '<div class="arch-detail">' +
                '<div class="d-flex align-items-center gap-2 mb-2">' +
                    '<span class="arch-sev arch-sev--' + this.escape(a.severity) + '">' + this.sevLabel(a.severity) + '</span>' +
                    '<strong>' + this.escape(a.title) + '</strong>' +
                    '<div class="arch-actions">' +
                        '<button class="btn btn-sm btn-outline-secondary" data-arch-detail-action="recheck"><i class="bi bi-arrow-repeat me-1"></i>' + t('按原条件复查', 'Recheck') + '</button>' +
                        '<button class="btn btn-sm btn-outline-secondary" data-arch-detail-action="export-md"><i class="bi bi-file-earmark-text me-1"></i>Markdown</button>' +
                        '<button class="btn btn-sm btn-outline-secondary" data-arch-detail-action="export-json"><i class="bi bi-download me-1"></i>JSON</button>' +
                        '<button class="btn btn-sm btn-outline-danger" data-arch-detail-action="delete"><i class="bi bi-trash"></i></button>' +
                        '<button class="btn btn-sm btn-outline-secondary" data-arch-detail-action="close"><i class="bi bi-x-lg"></i></button>' +
                    '</div>' +
                '</div>' +
                '<div class="arch-meta mb-2">' +
                    '<span>' + t('创建人 ', 'Created by ') + self.escape(a.createdBy || '—') + '</span>' +
                    '<span>' + t('创建时间 ', 'Created ') + self.fmtTime(a.createdAt) + '</span>' +
                    (a.clusterId ? '<span>' + t('集群 ', 'Cluster ') + self.escape(a.clusterId) + '</span>' : '') +
                    (a.routeId ? '<span>' + t('路由 ', 'Route ') + self.escape(a.routeId) + '</span>' : '') +
                    ((a.method || a.path) ? '<span>' + self.escape((a.method || '') + ' ' + (a.path || '')) + '</span>' : '') +
                '</div>' +
                '<div class="arch-form-grid">' +
                    '<div class="arch-form-field">' +
                        '<label>' + t('状态', 'Status') + '</label>' +
                        '<select class="form-select form-select-sm" id="arch-edit-status">' +
                            '<option value="open"' + (a.status === 'open' ? ' selected' : '') + '>' + t('待处理', 'Open') + '</option>' +
                            '<option value="investigating"' + (a.status === 'investigating' ? ' selected' : '') + '>' + t('排查中', 'Investigating') + '</option>' +
                            '<option value="resolved"' + (a.status === 'resolved' ? ' selected' : '') + '>' + t('已解决', 'Resolved') + '</option>' +
                        '</select>' +
                    '</div>' +
                    '<div class="arch-form-field">' +
                        '<label>' + t('级别', 'Severity') + '</label>' +
                        '<select class="form-select form-select-sm" id="arch-edit-severity">' +
                            '<option value="high"' + (a.severity === 'high' ? ' selected' : '') + '>' + t('高', 'High') + '</option>' +
                            '<option value="medium"' + (a.severity === 'medium' ? ' selected' : '') + '>' + t('中', 'Medium') + '</option>' +
                            '<option value="low"' + (a.severity === 'low' ? ' selected' : '') + '>' + t('低', 'Low') + '</option>' +
                        '</select>' +
                    '</div>' +
                    '<div class="arch-form-field arch-form-wide">' +
                        '<label>' + t('根因判断', 'Root cause') + '</label>' +
                        '<textarea class="form-control form-control-sm" id="arch-edit-cause" rows="2">' + this.escape(a.rootCause || '') + '</textarea>' +
                    '</div>' +
                    '<div class="arch-form-field arch-form-wide">' +
                        '<label>' + t('排查备注', 'Notes') + '</label>' +
                        '<textarea class="form-control form-control-sm" id="arch-edit-notes" rows="2">' + this.escape(a.notes || '') + '</textarea>' +
                    '</div>' +
                '</div>' +
                '<div class="d-flex justify-content-end mt-2">' +
                    '<button class="btn btn-sm btn-primary" data-arch-detail-action="save">' + t('保存状态与备注', 'Save status & notes') + '</button>' +
                '</div>' +
                snapshotHtml(snap, t('归档时快照', 'Snapshot at archive time')) +
                (recheck ? snapshotHtml(recheck, t('复查快照（' + this.fmtTime(a.recheckedAt) + '）', 'Recheck (' + this.fmtTime(a.recheckedAt) + ')')) : '') +
            '</div>';
        },

        saveDetail: async function () {
            if (!this._selectedId) return;
            try {
                await window.DashboardApi.endpoints.updateArchive(this._selectedId, {
                    status: this.val('arch-edit-status'),
                    severity: this.val('arch-edit-severity'),
                    rootCause: this.val('arch-edit-cause'),
                    notes: this.val('arch-edit-notes')
                });
                this.toast(t('已保存', 'Saved'));
                await this.load();
            } catch (e) {
                this.toast(e.message || t('保存失败', 'Save failed'), true);
            }
        },

        recheck: async function (id) {
            if (!id) return;
            try {
                var updated = await window.DashboardApi.endpoints.recheckArchive(id);
                this.toast(t('复查完成：快照已更新', 'Recheck completed: snapshot updated'));
                if (this._selectedId === id) {
                    this._detail = updated;
                    this.renderDetail();
                }
                await this.load();
            } catch (e) {
                this.toast(e.message || t('复查失败', 'Recheck failed'), true);
            }
        },

        remove: async function (id) {
            if (!id) return;
            if (!window.confirm(t('确认删除该归档？', 'Delete this archive?'))) return;
            try {
                await window.DashboardApi.endpoints.deleteArchive(id);
                if (this._selectedId === id) { this._selectedId = null; this._detail = null; this.renderDetail(); }
                this.toast(t('已删除', 'Deleted'));
                await this.load();
            } catch (e) {
                this.toast(e.message || t('删除失败', 'Delete failed'), true);
            }
        },

        export: async function (id, format) {
            if (!id) return;
            try {
                await window.DashboardApi.endpoints.exportArchive(id, format);
            } catch (e) {
                this.toast(e.message || t('导出失败', 'Export failed'), true);
            }
        },

        openLog: function (traceId) {
            if (!traceId) return;
            var dashboard = window.__dashboard || {};
            var prefix = dashboard.routePrefix || 'apigateway';
            var query = new URLSearchParams({ traceId: traceId, focusLog: '1' });
            window.location.href = '/' + prefix + '/logs?' + query.toString();
        },

        number: function (value) {
            return (Number(value) || 0).toLocaleString(isEn() ? 'en-US' : 'zh-CN');
        },

        escape: function (value) {
            return String(value == null ? '' : value)
                .replace(/&/g, '&amp;').replace(/</g, '&lt;')
                .replace(/>/g, '&gt;').replace(/"/g, '&quot;')
                .replace(/'/g, '&#39;');
        },

        toast: function (message, isError) {
            if (window.DashboardModals && window.DashboardModals.showToast) {
                window.DashboardModals.showToast(message, isError ? 'error' : 'success');
            } else if (isError) {
                window.alert(message);
            }
        }
    };

    window.ArchiveModule = ArchiveModule;
})();
