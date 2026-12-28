/**
 * Batch plugin binding dialog.
 *
 * Shared modal used by both the cluster list and the route list to bind one or
 * several plugins (capabilities) to multiple routes/clusters in one atomic call
 * to POST /api/plugin-bindings/batch-create-multi.
 *
 * Each capability card mirrors the single-binding editor: a schema-driven form
 * rendered via window.DashboardCapabilities (renderGroupedFields / readSchemaForm),
 * NOT a raw JSON textarea. Plugins with no editable schema fields bind with an
 * empty {} config (plugin defaults).
 *
 * Usage:
 *   window.DashboardBatchPlugin.openDialog({
 *     scope: 'Cluster' | 'Route',
 *     scopeIds: [...],
 *     scopeLabel: '集群' | '路由',
 *     onDone: function() { /* refresh list *​/ }
 *   });
 */
(function () {
    'use strict';

    var ns = (window.DashboardBatchPlugin = window.DashboardBatchPlugin || {});

    var state = {
        modal: null,
        opts: null,
        plugins: [],
        entries: [],
        nextEntryId: 1
    };

    function Cap() { return window.DashboardCapabilities || null; }

    function esc(value) {
        if (window.DashboardUtils && DashboardUtils.escapeHtml) return DashboardUtils.escapeHtml(String(value == null ? '' : value));
        return String(value == null ? '' : value)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    function __(key, fallback) {
        if (window.__ && typeof window.__ === 'function') {
            var v = window.__(key);
            return (v && v !== key) ? v : (fallback || key);
        }
        return fallback || key;
    }

    function scopeName(scope) {
        return scope === 'Route'
            ? __('batch.scope.route', '路由')
            : __('batch.scope.cluster', '集群');
    }

    function buildModalHtml() {
        var opts = state.opts;
        var scope = scopeName(opts.scope);
        return ''
            + '<div class="modal-header">'
            +   '<h5 class="modal-title"><i class="bi bi-plug me-2" style="color: var(--info-color);"></i>' + esc(__('batch.bindPluginTitle', '批量绑定能力')) + '</h5>'
            +   '<button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button>'
            + '</div>'
            + '<div class="modal-body">'
            +   '<div class="mb-3">'
            +     '<label class="form-label fw-semibold">' + esc(scope) + ' <span class="text-muted">(' + esc(__('batch.selected', '已选')) + ' ' + opts.scopeIds.length + ')</span></label>'
            +     '<div class="form-control-plaintext text-muted small" style="max-height:60px;overflow:auto;">' + opts.scopeIds.map(esc).join('、') + '</div>'
            +   '</div>'
            +   '<div class="d-flex align-items-center justify-content-between mb-2">'
            +     '<label class="form-label fw-semibold mb-0">' + esc(__('batch.capabilities', '已添加能力')) + '</label>'
            +     '<button type="button" class="btn btn-sm btn-outline-primary" id="batch-add-entry"><i class="bi bi-plus-lg me-1"></i>' + esc(__('batch.addCapability', '添加能力')) + '</button>'
            +   '</div>'
            +   '<div id="batch-plugin-entries"></div>'
            +   '<div class="d-flex gap-4 mb-2 mt-3">'
            +     '<div class="form-check form-switch">'
            +       '<input class="form-check-input" type="checkbox" id="batch-plugin-enabled" checked>'
            +       '<label class="form-check-label" for="batch-plugin-enabled">' + esc(__('batch.bindingEnabled', '启用绑定')) + '</label>'
            +     '</div>'
            +     '<div class="form-check form-switch">'
            +       '<input class="form-check-input" type="checkbox" id="batch-plugin-overwrite">'
            +       '<label class="form-check-label" for="batch-plugin-overwrite">' + esc(__('batch.overwrite', '覆盖已存在绑定')) + '</label>'
            +     '</div>'
            +   '</div>'
            +   '<div id="batch-plugin-result" class="mt-2"></div>'
            + '</div>'
            + '<div class="modal-footer">'
            +   '<button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal">' + esc(__('common.cancel', '取消')) + '</button>'
            +   '<button type="button" class="btn btn-primary" id="batch-plugin-submit">'
            +     '<i class="bi bi-check-lg"></i> ' + esc(__('batch.bind', '绑定'))
            +   '</button>'
            + '</div>';
    }

    function findEntry(id) {
        return state.entries.find(function (e) { return String(e.id) === String(id); });
    }

    function pluginOptions(selectedId) {
        var opts = '<option value="">' + esc(__('batch.selectPlugin', '请选择插件')) + '</option>';
        state.plugins.forEach(function (p) {
            opts += '<option value="' + esc(p.pluginId) + '"' + (p.pluginId === selectedId ? ' selected' : '') + '>'
                + esc(p.displayName || p.pluginId) + '</option>';
        });
        if (state.plugins.length === 0) {
            opts = '<option value="">' + esc(__('batch.noPluginForScope', '当前作用域无可用插件')) + '</option>';
        }
        return opts;
    }

    function createEntryCard(entry) {
        var card = document.createElement('div');
        card.className = 'border rounded p-3 mb-2';
        card.dataset.entryId = String(entry.id);
        card.innerHTML = ''
            + '<div class="d-flex align-items-center gap-2 mb-2">'
            +   '<select class="form-select form-select-sm batch-plugin-select" data-entry-id="' + esc(entry.id) + '"'
            +     (state.plugins.length === 0 ? ' disabled' : '') + '>'
            +     pluginOptions(entry.pluginId)
            +   '</select>'
            +   '<button type="button" class="btn btn-sm btn-outline-danger batch-entry-remove" data-entry-id="' + esc(entry.id) + '" title="' + esc(__('batch.removeCapability', '移除能力')) + '">'
            +     '<i class="bi bi-x-lg"></i>'
            +   '</button>'
            + '</div>'
            + '<div class="batch-plugin-meta form-text text-muted small mb-1"></div>'
            + '<div class="batch-plugin-schema-form" data-entry-id="' + esc(entry.id) + '"></div>'
            + '<div class="batch-plugin-schema-empty form-text text-muted small d-none">' + esc(__('batch.noSchema', '此插件无可配置项，将使用默认配置')) + '</div>';

        var select = card.querySelector('.batch-plugin-select');
        select.addEventListener('change', function () {
            applyPluginSelection(entry, select.value);
        });
        var removeBtn = card.querySelector('.batch-entry-remove');
        removeBtn.addEventListener('click', function () {
            removeEntry(entry.id);
        });
        return card;
    }

    function metaEl(entry) {
        var card = state.modal._element.querySelector('.batch-plugin-schema-form[data-entry-id="' + entry.id + '"]');
        return card ? card.closest('.border').querySelector('.batch-plugin-meta') : null;
    }

    function renderEntryForm(entry) {
        var card = state.modal._element.querySelector('.batch-plugin-schema-form[data-entry-id="' + entry.id + '"]');
        if (!card) return;
        var root = card.closest('.border');
        var meta = root.querySelector('.batch-plugin-meta');
        var emptyNotice = root.querySelector('.batch-plugin-schema-empty');
        var cap = Cap();
        entry.schema = entry.plugin && cap && cap.getPluginSchema ? cap.getPluginSchema(entry.plugin) : null;
        entry.config = cap && cap.applyDefaults ? cap.applyDefaults(entry.schema, {}) : {};

        if (entry.plugin) {
            meta.innerHTML = '<i class="bi bi-info-circle"></i> ' + esc(entry.plugin.displayName || entry.plugin.pluginId)
                + (entry.plugin.description ? ' — ' + esc(entry.plugin.description) : '')
                + ' <span class="badge bg-light text-dark ms-1">v' + esc(entry.plugin.version || '1') + '</span>';
        } else {
            meta.innerHTML = '';
        }

        card.replaceChildren();
        emptyNotice.classList.add('d-none');
        var schema = entry.schema;
        var hasFields = schema && schema.properties && Object.keys(schema.properties).length > 0;
        if (!hasFields) {
            if (entry.plugin) emptyNotice.classList.remove('d-none');
            return;
        }
        if (cap && cap.renderGroupedFields) {
            cap.renderGroupedFields(card, schema, entry.config, entry.plugin.pluginId);
        } else {
            emptyNotice.classList.remove('d-none');
        }
    }

    function applyPluginSelection(entry, pluginId) {
        entry.pluginId = pluginId || '';
        var p = state.plugins.find(function (x) { return x.pluginId === entry.pluginId; });
        entry.plugin = p || null;
        renderEntryForm(entry);
    }

    function addEntry(pluginId) {
        var entry = { id: state.nextEntryId++, pluginId: pluginId || '', plugin: null, schema: null, config: {} };
        state.entries.push(entry);
        var host = state.modal._element.querySelector('#batch-plugin-entries');
        var card = createEntryCard(entry);
        host.appendChild(card);
        if (entry.pluginId) applyPluginSelection(entry, entry.pluginId);
        updateSubmitLabel();
        return entry;
    }

    function removeEntry(id) {
        var idx = state.entries.findIndex(function (e) { return String(e.id) === String(id); });
        if (idx < 0) return;
        state.entries.splice(idx, 1);
        var card = state.modal._element.querySelector('#batch-plugin-entries > [data-entry-id="' + id + '"]');
        if (card) card.remove();
        if (state.entries.length === 0) addEntry('');
        updateSubmitLabel();
    }

    function updateSubmitLabel() {
        var btn = state.modal._element.querySelector('#batch-plugin-submit');
        if (!btn || btn.disabled) return;
        var count = state.entries.filter(function (e) { return !!e.pluginId; }).length;
        btn.innerHTML = '<i class="bi bi-check-lg"></i> ' + esc(__('batch.bind', '绑定')) + (count ? ' (' + count + ')' : '');
    }

    // Pull form values for every card into entry.config. Returns false when any
    // card fails schema validation so submit stays open for correction.
    function captureConfigs() {
        var cap = Cap();
        var entries = state.entries;
        for (var i = 0; i < entries.length; i++) {
            var entry = entries[i];
            if (!entry.pluginId) continue;
            if (!entry.schema) continue;
            var hasFields = entry.schema.properties && Object.keys(entry.schema.properties).length > 0;
            if (!hasFields) { entry.config = {}; continue; }
            if (cap && cap.readSchemaForm) {
                var host = state.modal._element.querySelector('.batch-plugin-schema-form[data-entry-id="' + entry.id + '"]');
                var collected = cap.readSchemaForm(host, entry.schema, entry.config);
                if (collected === null) return false;
                entry.config = collected;
            }
        }
        return true;
    }

    function ensureModal() {
        var existing = document.getElementById('batch-plugin-modal');
        if (existing) existing.remove();
        var el = document.createElement('div');
        el.id = 'batch-plugin-modal';
        el.className = 'modal fade';
        el.setAttribute('tabindex', '-1');
        el.innerHTML = '<div class="modal-dialog modal-lg modal-dialog-centered"><div class="modal-content">' + buildModalHtml() + '</div></div>';
        document.body.appendChild(el);
        state.modal = new bootstrap.Modal(el);
        el.addEventListener('hidden.bs.modal', function () { el.remove(); state.modal = null; });
        el.querySelector('#batch-plugin-submit').addEventListener('click', onSubmit);
        el.querySelector('#batch-add-entry').addEventListener('click', function () { addEntry(''); });
        return el;
    }

    function loadPlugins() {
        state.plugins = [];
        var host = state.modal._element.querySelector('#batch-plugin-entries');
        host.innerHTML = '<div class="text-muted small py-2"><span class="spinner-border spinner-border-sm me-1"></span>'
            + esc(__('batch.loading', '加载中...')) + '</div>';
        window.DashboardApi.endpoints.getInstalledPlugins()
            .then(function (resp) {
                if (!state.modal) return;
                var list = (resp && resp.data) || resp || [];
                if (!Array.isArray(list)) list = list && list.items ? list.items : [];
                state.plugins = list.filter(function (p) {
                    var scopes = p.scopes || p.Scopes || [];
                    return scopes.some(function (s) {
                        var v = typeof s === 'string' ? s : (s.name || s);
                        return String(v).toLowerCase() === state.opts.scope.toLowerCase();
                    });
                });
                host.innerHTML = '';
                state.entries = [];
                addEntry('');
            })
            .catch(function () {
                if (!state.modal) return;
                host.innerHTML = '<div class="alert alert-danger py-2 mb-0">' + esc(__('batch.loadFailed', '插件加载失败')) + '</div>';
            });
    }

    function setResult(html) {
        var el = state.modal && state.modal._element.querySelector('#batch-plugin-result');
        if (el) el.innerHTML = html;
    }

    function setSubmitting(flag) {
        var btn = state.modal && state.modal._element.querySelector('#batch-plugin-submit');
        if (!btn) return;
        btn.disabled = !!flag;
        btn.innerHTML = flag
            ? '<span class="spinner-border spinner-border-sm"></span>'
            : '<i class="bi bi-check-lg"></i> ' + esc(__('batch.bind', '绑定'));
        if (!flag) updateSubmitLabel();
    }

    function onSubmit() {
        var el = state.modal._element;
        var enabled = el.querySelector('#batch-plugin-enabled').checked;
        var overwrite = el.querySelector('#batch-plugin-overwrite').checked;
        var selected = state.entries.filter(function (e) { return !!e.pluginId; });

        if (selected.length === 0) {
            setResult('<div class="alert alert-warning py-2 mb-0"><i class="bi bi-exclamation-triangle"></i> ' + esc(__('batch.selectPluginFirst', '请先选择插件')) + '</div>');
            return;
        }

        var ids = {};
        for (var i = 0; i < selected.length; i++) {
            var pid = selected[i].pluginId;
            if (ids[pid]) {
                setResult('<div class="alert alert-warning py-2 mb-0"><i class="bi bi-exclamation-triangle"></i> '
                    + esc(__('batch.duplicatePlugin', '同一能力不能重复添加')) + ': ' + esc(pid) + '</div>');
                return;
            }
            ids[pid] = true;
        }

        if (!captureConfigs()) {
            setResult('<div class="alert alert-warning py-2 mb-0"><i class="bi bi-exclamation-triangle"></i> ' + esc(__('batch.validationError', '请检查表单填写')) + '</div>');
            return;
        }

        var cap = Cap();
        var bindings = selected.map(function (entry) {
            var schemaVersion = 1;
            if (cap && cap.getPluginSchemaVersion) schemaVersion = cap.getPluginSchemaVersion(entry.plugin);
            return {
                pluginId: entry.pluginId,
                configJson: JSON.stringify(entry.config || {}),
                enabled: enabled,
                schemaVersion: schemaVersion,
                order: 0
            };
        });

        setSubmitting(true);
        setResult('');
        window.DashboardApi.endpoints.batchCreateMultipleBindings({
            scope: state.opts.scope,
            scopeIds: state.opts.scopeIds,
            bindings: bindings,
            overwriteExisting: overwrite
        }).then(function (resp) {
            var data = (resp && resp.data) || resp || {};
            var succeeded = data.succeeded != null ? data.succeeded : (data.total || 0);
            var failed = data.failed != null ? data.failed : 0;
            var items = data.items || [];
            if (failed === 0) {
                setResult('<div class="alert alert-success py-2 mb-0"><i class="bi bi-check-circle"></i> '
                    + esc(__('batch.bindSuccess', '绑定成功') + ' (' + succeeded + ')') + '</div>');
                setTimeout(function () {
                    if (state.modal) state.modal.hide();
                    if (state.opts.onDone) state.opts.onDone();
                }, 800);
            } else {
                var failedList = items.filter(function (it) { return !it.success; })
                    .map(function (it) { return '<li>' + esc(it.id) + ' — ' + esc(it.message) + '</li>'; }).join('');
                setResult('<div class="alert alert-warning py-2 mb-0"><i class="bi bi-exclamation-triangle"></i> '
                    + esc(__('batch.bindPartial', '部分失败') + ' (' + succeeded + '/' + data.total + ')')
                    + (failedList ? '<ul class="mb-0 mt-1 small">' + failedList + '</ul>' : '') + '</div>');
            }
        }).catch(function (e) {
            setResult('<div class="alert alert-danger py-2 mb-0"><i class="bi bi-x-circle"></i> ' + esc(e.message || __('api.requestFailed', '请求失败')) + '</div>');
        }).finally(function () { setSubmitting(false); });
    }

    ns.openDialog = function (opts) {
        if (!opts || !opts.scope || !opts.scopeIds || opts.scopeIds.length === 0) return;
        state.opts = opts;
        state.plugins = [];
        state.entries = [];
        state.nextEntryId = 1;
        ensureModal();
        loadPlugins();
        state.modal.show();
    };
})();
