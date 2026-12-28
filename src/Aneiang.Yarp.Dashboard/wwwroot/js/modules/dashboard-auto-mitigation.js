/**
 * Auto-mitigation management: policy CRUD, dry-run simulation, manual execution and ledger.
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

    var Module = {
        initialized: false,
        policies: [],
        actions: [],
        editingId: null,

        init: function () {
            if (this.initialized) return;
            this.initialized = true;
            window.AutoMitigationModule = this;
            var self = this;

            var byId = function (id) { return document.getElementById(id); };
            byId('am-new-btn').addEventListener('click', function () { self.openForm(null); });
            byId('am-form-close').addEventListener('click', function () { self.closeForm(); });
            byId('am-form-cancel').addEventListener('click', function () { self.closeForm(); });
            byId('am-form-submit').addEventListener('click', function () { self.submitForm(); });
            byId('am-refresh-btn').addEventListener('click', function () { self.load(); });

            byId('am-policies').addEventListener('click', function (e) {
                var btn = e.target.closest('[data-am-action]');
                if (!btn) return;
                var id = btn.getAttribute('data-policy-id');
                var action = btn.getAttribute('data-am-action');
                if (action === 'edit') {
                    var p = self.policies.find(function (x) { return x.id === id; });
                    if (p) self.openForm(p);
                } else if (action === 'delete') {
                    self.run('/api/auto-mitigation/' + encodeURIComponent(id), 'DELETE', null, t('策略已删除', 'Policy deleted'));
                } else if (action === 'simulate') {
                    self.run('/api/auto-mitigation/' + encodeURIComponent(id) + '/simulate', 'POST', {}, null, 'simulate');
                } else if (action === 'execute') {
                    self.run('/api/auto-mitigation/' + encodeURIComponent(id) + '/execute', 'POST', {}, null, 'execute');
                } else if (action === 'restore') {
                    self.run('/api/auto-mitigation/' + encodeURIComponent(id) + '/restore', 'POST', {}, null, 'restore');
                }
            });

            this.load();
        },

        load: async function () {
            try {
                var data = await window.DashboardApi.get('/api/auto-mitigation', { limit: 100 });
                if (!data) return;
                this.policies = data.policies || [];
                this.actions = data.actions || [];
                this.renderPolicies();
                this.renderActions();
            } catch (err) {
                console.error('[AutoMitigation] load failed:', err);
            }
        },

        renderPolicies: function () {
            var box = document.getElementById('am-policies');
            if (this.policies.length === 0) {
                box.innerHTML = '<div class="am-empty">' + t('暂无自动止血策略。策略默认 Dry-Run，可先模拟验证。', 'No policies yet. Policies default to Dry-Run; simulate before enabling.') + '</div>';
                return;
            }
            var self = this;
            box.innerHTML = this.policies.map(function (p) {
                var chips = '<span class="am-chip ' + (p.enabled ? 'am-chip--on' : '') + '">' + (p.enabled ? t('启用', 'Enabled') : t('停用', 'Disabled')) + '</span>'
                    + '<span class="am-chip ' + (p.dryRun ? 'am-chip--dry' : '') + '">' + (p.dryRun ? 'DRY-RUN' : 'LIVE') + '</span>'
                    + '<span class="am-chip">' + esc(p.scopeKind) + (p.scope ? ':' + esc(p.scope) : '') + '</span>';
                var meta = esc(p.trigger) + ' > ' + esc(p.threshold)
                    + ' · ' + esc(p.action) + ' · ' + t('窗口', 'window') + ' ' + p.windowSeconds + 's'
                    + ' · ' + t('持续', 'for') + ' ' + p.forSeconds + 's'
                    + ' · ' + t('最小样本', 'min') + ' ' + p.minSamples
                    + ' · ' + t('冷却', 'cooldown') + ' ' + p.cooldownSeconds + 's'
                    + ' · ' + t('单次上限', 'maxStep') + ' ' + p.maxStepPercent + '%'
                    + (p.lastExecutedAt ? ' · ' + t('最近执行', 'last') + ': ' + esc(p.lastExecutedAt) : '');
                return '<div class="am-card"><div class="am-card-head">'
                    + '<span class="am-title">' + esc(p.name) + '</span>' + chips
                    + '<div class="am-actions">'
                    + '<button class="btn btn-sm btn-outline-secondary" data-am-action="simulate" data-policy-id="' + esc(p.id) + '">' + t('模拟', 'Simulate') + '</button>'
                    + '<button class="btn btn-sm btn-outline-primary" data-am-action="execute" data-policy-id="' + esc(p.id) + '">' + t('立即执行', 'Run now') + '</button>'
                    + '<button class="btn btn-sm btn-outline-secondary" data-am-action="restore" data-policy-id="' + esc(p.id) + '">' + t('恢复', 'Restore') + '</button>'
                    + '<button class="btn btn-sm btn-outline-secondary" data-am-action="edit" data-policy-id="' + esc(p.id) + '">' + t('编辑', 'Edit') + '</button>'
                    + '<button class="btn btn-sm btn-outline-danger" data-am-action="delete" data-policy-id="' + esc(p.id) + '">' + t('删除', 'Delete') + '</button>'
                    + '</div></div><div class="am-meta">' + meta + '</div></div>';
            }).join('');
        },

        renderActions: function () {
            var box = document.getElementById('am-actions');
            if (this.actions.length === 0) {
                box.innerHTML = '<div class="am-empty">' + t('暂无执行记录', 'No actions recorded') + '</div>';
                return;
            }
            var rows = this.actions.slice(0, 100).map(function (a) {
                return '<tr>'
                    + '<td>' + esc(a.executedAt) + '</td>'
                    + '<td>' + esc(a.policyId.slice(0, 8)) + '</td>'
                    + '<td>' + esc(a.action) + '</td>'
                    + '<td>' + esc(a.target || '—') + '</td>'
                    + '<td>' + esc(a.mode) + '</td>'
                    + '<td>' + (a.success ? '<span class="text-success">OK</span>' : '<span class="text-danger">FAIL</span>') + '</td>'
                    + '<td>' + esc(a.message || '') + '</td>'
                    + '</tr>';
            }).join('');
            box.innerHTML = '<table class="am-table"><thead><tr>'
                + '<th>' + t('时间', 'Time') + '</th><th>Policy</th><th>' + t('动作', 'Action') + '</th><th>Target</th>'
                + '<th>Mode</th><th>' + t('结果', 'Result') + '</th><th>' + t('说明', 'Message') + '</th>'
                + '</tr></thead><tbody>' + rows + '</tbody></table>';
        },

        openForm: function (policy) {
            this.editingId = policy ? policy.id : null;
            var v = function (id, value) { document.getElementById(id).value = value == null ? '' : value; };
            document.getElementById('am-form-title').textContent = policy
                ? t('编辑自动止血策略', 'Edit auto-mitigation policy')
                : t('新建自动止血策略', 'New auto-mitigation policy');
            v('am-name', policy && policy.name);
            v('am-scope-kind', (policy && policy.scopeKind) || 'Global');
            v('am-scope', policy && policy.scope);
            v('am-cluster', policy && policy.clusterId);
            v('am-trigger', (policy && policy.trigger) || 'GatewayErrorRate');
            v('am-threshold', (policy && policy.threshold) != null ? policy.threshold : 0.1);
            v('am-window', (policy && policy.windowSeconds) || 60);
            v('am-for', (policy && policy.forSeconds) != null ? policy.forSeconds : 60);
            v('am-min', (policy && policy.minSamples) || 20);
            v('am-action', (policy && policy.action) || 'DrainDestination');
            v('am-action-value', policy && policy.actionValue);
            v('am-max-step', (policy && policy.maxStepPercent) || 50);
            v('am-cooldown', (policy && policy.cooldownSeconds) != null ? policy.cooldownSeconds : 300);
            document.getElementById('am-enabled').checked = !!(policy && policy.enabled);
            document.getElementById('am-dryrun').checked = policy ? !!policy.dryRun : true;
            document.getElementById('am-form').style.display = 'block';
        },

        closeForm: function () {
            document.getElementById('am-form').style.display = 'none';
            this.editingId = null;
        },

        submitForm: async function () {
            var val = function (id) { return document.getElementById(id).value.trim(); };
            var payload = {
                id: this.editingId || undefined,
                name: val('am-name'),
                scopeKind: val('am-scope-kind'),
                scope: val('am-scope') || null,
                clusterId: val('am-cluster') || null,
                trigger: val('am-trigger'),
                threshold: parseFloat(val('am-threshold')),
                windowSeconds: parseInt(val('am-window'), 10),
                forSeconds: parseInt(val('am-for'), 10),
                minSamples: parseInt(val('am-min'), 10),
                action: val('am-action'),
                actionValue: val('am-action-value') || null,
                maxStepPercent: parseInt(val('am-max-step'), 10),
                cooldownSeconds: parseInt(val('am-cooldown'), 10),
                enabled: document.getElementById('am-enabled').checked,
                dryRun: document.getElementById('am-dryrun').checked,
            };
            try {
                var url = this.editingId
                    ? '/api/auto-mitigation/' + encodeURIComponent(this.editingId)
                    : '/api/auto-mitigation';
                var res = await window.DashboardApi.request(url, {
                    method: this.editingId ? 'PUT' : 'POST',
                    body: payload,
                });
                if (res) {
                    this.closeForm();
                    await this.load();
                    this.notify(t('策略已保存', 'Policy saved'), 'success');
                }
            } catch (err) {
                this.notify(t('保存失败：', 'Save failed: ') + err.message, 'error');
            }
        },

        run: async function (url, method, body, successMessage, mode) {
            try {
                var res = await window.DashboardApi.request(url, { method: method, body: body });
                await this.load();
                if (successMessage) {
                    this.notify(successMessage, 'success');
                } else if (mode === 'simulate' || mode === 'execute' || mode === 'restore') {
                    var msg = res && res.result ? res.result.message : (res && res.message) || JSON.stringify(res || {});
                    this.showSim(mode, msg, res);
                }
            } catch (err) {
                this.notify(t('操作失败：', 'Operation failed: ') + err.message, 'error');
            }
        },

        showSim: function (mode, message, res) {
            var box = document.getElementById('am-sim');
            var decision = res && res.decision;
            box.innerHTML = '<strong>' + t('执行结果', 'Result') + ' · ' + esc(mode) + '</strong>'
                + '<div style="font-size:12px;margin-top:6px;">' + esc(message) + '</div>'
                + (decision
                    ? '<div class="am-meta">' + t('可安全执行', 'Can execute') + ': ' + (decision.canExecute ? 'yes' : 'no')
                    + ' · DryRun: ' + decision.dryRun + '</div>'
                    : '');
            box.style.display = 'block';
        },

        notify: function (message, kind) {
            if (window.DashboardModals) {
                if (kind === 'error' && window.DashboardModals.showError) window.DashboardModals.showError(message);
                else if (window.DashboardModals.showSuccess) window.DashboardModals.showSuccess(message);
            }
        },
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { Module.init(); });
    } else {
        Module.init();
    }
})();
