/**
 * One-screen incident view: opens from any TraceId or monitor error entry and renders
 * local deterministic root-cause evidence, request context, baseline and config changes.
 * Delegated data attributes: [data-incident-trace], [data-incident-correlation].
 */
(function () {
    'use strict';

    var isEn = function () {
        var locale = document.documentElement.lang;
        if (window.DashboardI18n && window.DashboardI18n.getLocale) locale = window.DashboardI18n.getLocale();
        return locale === 'en-US';
    };
    var t = function (zh, en) { return isEn() ? en : zh; };
    var esc = function (v) {
        return window.DashboardUtils && window.DashboardUtils.escapeHtml
            ? window.DashboardUtils.escapeHtml(v == null ? '' : String(v))
            : String(v == null ? '' : v).replace(/[&<>"']/g, function (c) {
                return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
            });
    };

    var Incident = {
        initialized: false,
        backdrop: null,
        drawer: null,
        body: null,
        title: null,
        _traceId: null,

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.DashboardIncident = this;
            var self = this;

            this.backdrop = document.createElement('div');
            this.backdrop.className = 'mon-drawer-backdrop';
            this.backdrop.hidden = true;
            this.backdrop.addEventListener('click', function () { self.close(); });

            this.drawer = document.createElement('div');
            this.drawer.className = 'mon-detail-drawer';
            this.drawer.id = 'incident-drawer';
            this.drawer.hidden = true;
            this.drawer.innerHTML =
                '<div style="display:flex;align-items:center;justify-content:space-between;padding:14px 18px;border-bottom:1px solid var(--border-color,#e5e7eb);background:var(--card-bg,#fff);gap:12px;">' +
                '  <div style="min-width:0;"><div style="font-size:14px;font-weight:600;">' + t('事故视图', 'Incident view') + '</div>' +
                '  <div class="incident-subtitle text-muted" style="font-size:12px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"></div></div>' +
                '  <button type="button" class="btn btn-sm btn-outline-secondary" data-incident-close>' + t('关闭', 'Close') + '</button>' +
                '</div>' +
                '<div class="mon-detail-drawer-body incident-body"></div>';
            this.body = this.drawer.querySelector('.incident-body');
            this.title = this.drawer.querySelector('.incident-subtitle');

            document.body.appendChild(this.backdrop);
            document.body.appendChild(this.drawer);

            this.drawer.addEventListener('click', function (e) {
                if (e.target.closest('[data-incident-close]')) { self.close(); return; }
                var traceBtn = e.target.closest('[data-incident-open-trace]');
                if (traceBtn) {
                    var tid = traceBtn.getAttribute('data-incident-open-trace');
                    if (tid) self.open(tid);
                    return;
                }
                var copyBtn = e.target.closest('[data-incident-copy]');
                if (copyBtn && navigator.clipboard && self._traceId) {
                    navigator.clipboard.writeText(self._traceId).catch(function () {});
                    copyBtn.textContent = t('已复制', 'Copied');
                    return;
                }
                var archiveBtn = e.target.closest('[data-incident-archive]');
                if (archiveBtn) self.archiveCurrent(archiveBtn);
            });

            document.addEventListener('keydown', function (e) {
                if (e.key === 'Escape' && !self.drawer.hidden) self.close();
            });

            document.addEventListener('click', function (e) {
                var traceEl = e.target.closest('[data-incident-trace]');
                if (traceEl) {
                    var traceId = traceEl.getAttribute('data-incident-trace');
                    if (traceId) { e.preventDefault(); e.stopPropagation(); self.open(traceId); }
                    return;
                }
                var corrEl = e.target.closest('[data-incident-correlation]');
                if (corrEl) {
                    e.preventDefault();
                    e.stopPropagation();
                    self.openCorrelation(
                        corrEl.getAttribute('data-incident-cluster') || null,
                        corrEl.getAttribute('data-incident-error') || null
                    );
                }
            });

            var params = new URLSearchParams(window.location.search);
            var deepTrace = params.get('incidentTraceId') || params.get('incident');
            if (deepTrace) this.open(deepTrace);
        },

        show: function (subtitle) {
            this.title.textContent = subtitle || '';
            this.backdrop.hidden = false;
            this.drawer.hidden = false;
            document.body.classList.add('mon-drawer-open');
        },

        close: function () {
            this.backdrop.hidden = true;
            this.drawer.hidden = true;
            document.body.classList.remove('mon-drawer-open');
            this._traceId = null;
        },

        open: async function (traceId) {
            if (!traceId || !window.DashboardApi || !window.DashboardApi.endpoints) return;
            this._traceId = traceId;
            this.show(traceId);
            this.body.innerHTML = '<div class="text-muted" style="padding:24px 0;">' + t('加载事故现场...', 'Loading incident...') + '</div>';
            try {
                var data = await window.DashboardApi.endpoints.getIncidentTrace(traceId);
                if (!data || data.code === 404) {
                    this.body.innerHTML = '<div class="text-muted" style="padding:24px 0;">' + t('未找到该 TraceId 的日志（可能已过期或未开启持久化）', 'No log found for this TraceId (expired or persistence disabled)') + '</div>';
                    return;
                }
                this.renderTrace(data);
            } catch (e) {
                this.body.innerHTML = '<div style="color:var(--danger-color,#dc2626);padding:24px 0;">' + esc(e.message || 'Load failed') + '</div>';
            }
        },

        openCorrelation: async function (clusterId, gatewayError) {
            this._traceId = null;
            var label = clusterId || gatewayError || t('全局', 'Global');
            this.show(label);
            this.body.innerHTML = '<div class="text-muted" style="padding:24px 0;">' + t('加载关联故障...', 'Loading correlated failures...') + '</div>';
            try {
                var data = await window.DashboardApi.endpoints.getIncidentCorrelation({
                    clusterId: clusterId || undefined,
                    gatewayError: gatewayError || undefined,
                    windowMinutes: 10
                });
                this.renderCorrelation(data, label);
            } catch (e) {
                this.body.innerHTML = '<div style="color:var(--danger-color,#dc2626);padding:24px 0;">' + esc(e.message || 'Load failed') + '</div>';
            }
        },

        renderTrace: function (d) {
            var rc = d.rootCause || {};
            var b = d.baseline || {};
            var detail = d.detail || null;
            var parts = [];

            parts.push(this.section(
                t('根因判断（本地规则）', 'Root cause (local rules)'),
                '<div style="font-size:14px;font-weight:600;margin-bottom:6px;">' + esc(rc.summary || t('无明确异常', 'No clear anomaly')) + '</div>' +
                '<div class="text-muted" style="font-size:12px;margin-bottom:8px;">' + esc(rc.category || 'unknown') + ' / ' + esc(rc.code || 'unknown') + '</div>' +
                (rc.evidence && rc.evidence.length
                    ? '<ul style="margin:0;padding-left:18px;font-size:12px;line-height:1.7;">' + rc.evidence.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>'
                    : '')
            ));

            var rows = [
                [t('方法 / 路径', 'Method / Path'), (d.method || '') + ' ' + (d.path || '')],
                [t('状态 / 耗时', 'Status / Elapsed'), (d.statusCode == null ? '-' : d.statusCode) + ' / ' + (d.elapsedMs == null ? '-' : Math.round(d.elapsedMs) + ' ms')],
                [t('错误分类', 'Error type'), d.errorType || '-'],
                [t('网关错误', 'Gateway error'), d.gatewayError || '-'],
                [t('目标节点', 'Destination'), d.destination || '-'],
                [t('路由 / 集群', 'Route / Cluster'), (d.routeId || '-') + ' / ' + (d.clusterId || '-')],
                [t('配置版本', 'Config version'), (d.configVersion == null ? '-' : 'v' + d.configVersion) + (d.currentConfigVersion != null ? ' (current v' + d.currentConfigVersion + ')' : '')],
                [t('插件链', 'Plugin chain'), d.pluginChain || '-'],
                [t('实例', 'Instance'), d.instanceId || '-']
            ];
            parts.push(this.section(
                t('请求上下文', 'Request context'),
                '<table class="table table-sm mb-0" style="font-size:12px;">' + rows.map(function (r) {
                    return '<tr><td style="width:130px;color:var(--muted-foreground,#64748b);">' + esc(r[0]) + '</td><td style="word-break:break-all;">' + esc(r[1]) + '</td></tr>';
                }).join('') + '</table>'
            ));

            if (detail) {
                var detailRows = [
                    [t('请求头', 'Request headers'), detail.requestHeaders ? JSON.stringify(detail.requestHeaders) : ''],
                    [t('请求体', 'Request body'), detail.requestBody || ''],
                    [t('响应体', 'Response body'), detail.responseBody || ''],
                    [t('异常', 'Exception'), detail.exception || '']
                ].filter(function (r) { return r[1]; });
                if (detailRows.length) {
                    parts.push(this.section(
                        t('报文详情', 'Payload'),
                        detailRows.map(function (r) {
                            return '<div style="font-size:12px;font-weight:600;margin-top:8px;">' + esc(r[0]) + '</div><pre style="max-height:180px;overflow:auto;white-space:pre-wrap;word-break:break-all;font-size:11px;background:var(--secondary,#f1f5f9);padding:8px;border-radius:6px;">' + esc(r[1]) + '</pre>';
                        }).join('')
                    ));
                }
            }

            if (b.totalCount) {
                var destRows = (b.destinations || []).map(function (x) {
                    return '<tr><td style="word-break:break-all;">' + esc(x.name) + '</td><td>' + x.count + '</td><td>' + x.errorCount + '</td><td>' + Math.round(x.errorRate * 100) + '%</td></tr>';
                }).join('');
                parts.push(this.section(
                    t('同路由近 ' + b.windowMinutes + ' 分钟基线', 'Same-route baseline (±' + Math.ceil(b.windowMinutes / 2) + ' min)'),
                    '<div style="font-size:12px;line-height:1.8;">' +
                    t('请求', 'Requests') + ': ' + b.totalCount + ' · ' +
                    t('错误率', 'Error rate') + ': ' + Math.round(b.errorRate * 100) + '% · ' +
                    t('网关错误', 'Gateway errors') + ': ' + b.gatewayErrorCount + ' · ' +
                    t('下游错误', 'Downstream errors') + ': ' + b.downstreamErrorCount + ' · p95: ' + Math.round(b.p95Ms) + 'ms</div>' +
                    (destRows ? '<table class="table table-sm mt-2 mb-0" style="font-size:12px;"><thead><tr><th>' + t('目标节点', 'Destination') + '</th><th>' + t('调用', 'Count') + '</th><th>' + t('错误', 'Errors') + '</th><th>' + t('错误率', 'Rate') + '</th></tr></thead><tbody>' + destRows + '</tbody></table>' : '')
                ));
            }

            if (d.configChanges && d.configChanges.length) {
                parts.push(this.section(
                    t('同期配置变更', 'Nearby config changes'),
                    '<ul style="margin:0;padding-left:18px;font-size:12px;line-height:1.7;">' + d.configChanges.map(function (c) {
                        return '<li>' + esc(c.timestamp) + ' — ' + esc(c.description || c.versionId) + '</li>';
                    }).join('') + '</ul>'
                ));
            }

            if (d.relatedSamples && d.relatedSamples.length) {
                parts.push(this.section(
                    t('同类错误请求', 'Related failures'),
                    '<div style="display:flex;flex-direction:column;gap:4px;">' + d.relatedSamples.map(function (s) {
                        return '<button type="button" class="btn btn-sm btn-link text-start p-0" style="font-size:12px;" data-incident-open-trace="' + esc(s.traceId) + '">' +
                            esc(s.traceId.slice(0, 16)) + '… · ' + esc(s.statusCode || '-') + ' · ' + esc(s.gatewayError || s.destination || '') + '</button>';
                    }).join('') + '</div>'
                ));
            }

            parts.push(
                '<div style="display:flex;gap:8px;margin-top:16px;flex-wrap:wrap;">' +
                '<button type="button" class="btn btn-sm btn-outline-primary" data-incident-copy>' + t('复制 TraceId', 'Copy TraceId') + '</button>' +
                '<button type="button" class="btn btn-sm btn-outline-secondary" data-incident-archive>' + t('归档现场', 'Archive this scene') + '</button>' +
                '</div>'
            );
            this.body.innerHTML = parts.join('');
        },

        renderCorrelation: function (d, label) {
            var groups = (d.groups || []).map(function (g) {
                return '<tr><td style="word-break:break-all;">' + esc(g.name) + '</td><td>' + g.count + '</td><td>' + g.errorCount + '</td><td>' + Math.round(g.errorRate * 100) + '%</td></tr>';
            }).join('');
            var samples = (d.samples || []).map(function (s) {
                return '<button type="button" class="btn btn-sm btn-link text-start p-0" style="font-size:12px;" data-incident-open-trace="' + esc(s.traceId) + '">' +
                    esc(s.traceId.slice(0, 16)) + '… · ' + esc(s.statusCode || '-') + ' · ' + esc(s.gatewayError || s.destination || '') + '</button>';
            }).join('');
            this.body.innerHTML =
                this.section(t('关联范围', 'Scope'), '<div style="font-size:12px;">' + esc(label) + ' · ' + t('近', 'Last') + ' ' + d.windowMinutes + ' min · ' + d.sampleCount + ' ' + t('条错误样本', 'error samples') + '</div>') +
                (groups ? this.section(t('按根因维度分组', 'Grouped by cause'), '<table class="table table-sm mb-0" style="font-size:12px;"><thead><tr><th>' + t('分组', 'Group') + '</th><th>' + t('调用', 'Count') + '</th><th>' + t('网关错误', 'Gateway errors') + '</th><th>' + t('错误率', 'Rate') + '</th></tr></thead><tbody>' + groups + '</tbody></table>') : '') +
                (samples ? this.section(t('代表请求', 'Representative requests'), '<div style="display:flex;flex-direction:column;gap:4px;">' + samples + '</div>') : '');
        },

        section: function (title, html) {
            return '<div style="margin-bottom:16px;">' +
                '<div style="font-size:12px;font-weight:600;color:var(--muted-foreground,#64748b);text-transform:uppercase;letter-spacing:.04em;margin-bottom:6px;">' + esc(title) + '</div>' +
                '<div style="background:var(--card-bg,#fff);border:1px solid var(--border-color,#e5e7eb);border-radius:8px;padding:12px;">' + html + '</div>' +
                '</div>';
        },

        archiveCurrent: async function (btn) {
            if (!this._traceId || !window.DashboardApi || !window.DashboardApi.endpoints) return;
            btn.disabled = true;
            try {
                await window.DashboardApi.endpoints.createArchive({
                    title: t('事故现场', 'Incident') + ' ' + this._traceId.slice(0, 12),
                    filter: { traceId: this._traceId, windowHours: 24 }
                });
                btn.textContent = t('已归档', 'Archived');
            } catch (e) {
                btn.disabled = false;
                btn.textContent = t('归档失败', 'Archive failed');
            }
        }
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { Incident.init(); });
    } else {
        Incident.init();
    }
})();
