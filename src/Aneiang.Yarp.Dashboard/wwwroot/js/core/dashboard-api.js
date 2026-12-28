/**
 * Dashboard API Layer - Unified API client with authentication
 */
(function() {
    'use strict';

    window.DashboardApi = window.DashboardApi || {};

    let config = {
        baseUrl: '',
        token: null,
        timeout: 30000,
        retries: 0
    };

    window.DashboardApi.init = function() {
        const dashboard = window.__dashboard;
        if (dashboard) {
            config.baseUrl = dashboard.basePath || '';
        }
        // Warm the config version so the first save already carries a precondition.
        setTimeout(() => window.DashboardApi.loadConfigVersion(), 0);
    };

    /*
     * The session lives in an HttpOnly cookie, so there is nothing here for a script to hold.
     * These two stay as no-ops because call sites and older pages still reference them; deleting
     * them would turn every remaining reference into a TypeError at exactly the wrong moment.
     */
    window.DashboardApi.setToken = function() { };

    window.DashboardApi.getToken = function() { return null; };

    /*
     * Optimistic concurrency for configuration writes.
     *
     * The version is captured when the page loads and echoed back on every config
     * mutation. If another operator saved in the meantime the server answers 409 and
     * the user is told to reload instead of both writes silently merging.
     *
     * Read-only config helpers (state / validate / policies) are excluded even though
     * some of them use POST.
     */
    let configVersion = null;

    // Both API families mutate configuration: /api/config/* is the dashboard's own CRUD,
    // /api/gateway/* is the client self-registration surface (register-route, clusters,
    // batch). The second one used to be missed, so the register page could overwrite a
    // concurrent edit unnoticed. Deletion counts too — that is how "I saved and it vanished"
    // happens.
    function isConfigMutation(method, url) {
        if (!method || method.toUpperCase() === 'GET') return false;
        if (/\/api\/config\//.test(url)) {
            return !/\/(state|validate|policies|integrity)(\/|\?|$)/.test(url);
        }
        if (/\/api\/gateway\//.test(url)) {
            // Heartbeats and pings fire on a timer; stamping them would race with real
            // edits and make every save look stale.
            if (/\/(heartbeat|ping)(\/|\?|$)/.test(url)) return false;
            if (/\/routes(\/|\?|$)/.test(url) && method.toUpperCase() === 'GET') return false;
            return true;
        }
        return false;
    }

    window.DashboardApi.loadConfigVersion = async function() {
        try {
            const state = await window.DashboardApi.request('/api/config/state', { silent: true });
            configVersion = state && typeof state.version === 'number' ? state.version : null;
        } catch (_) {
            configVersion = null;
        }
        return configVersion;
    };

    window.DashboardApi.getConfigVersion = function() { return configVersion; };

    /*
     * Turns the server's role-refusal reason code into text the reader can act on.
     * The codes come from DashboardRolePolicy; anything unknown falls through to the
     * server's own message rather than being swallowed.
     */
    function describeDenial(reason) {
        const dict = (window.__dashboard && window.__dashboard.I18N) || {};
        const role = (window.DashboardPermissions && window.DashboardPermissions.role) ? window.DashboardPermissions.role() : '';
        const roleLabel = (role && dict['auth.role.' + role]) || role;
        const key = reason === 'read-only' ? 'auth.denied.readOnly'
            : reason === 'admin-required' ? 'auth.denied.adminRequired'
            : null;
        if (!key || !dict[key]) return null;
        return dict[key].replace('{role}', roleLabel);
    }

    window.DashboardApi.request = async function(url, options = {}) {
        const {
            method = 'GET',
            body = null,
            headers = {},
            timeout = config.timeout,
            parseJson = true,
            requireAuth = true,
            silent = false
        } = options;

        const fullUrl = url.startsWith('http') ? url : `${config.baseUrl}${url}`;

        const requestHeaders = {
            'Content-Type': 'application/json',
            // The session is a cookie, and cookies ride along on cross-site form posts too. This
            // header is the browser-level thing an attacker's page cannot add without a CORS
            // preflight the gateway will not grant, so the server uses its presence to tell a real
            // dashboard request from a forged one.
            'X-Requested-With': 'XMLHttpRequest',
            ...headers
        };

        // No Authorization header: the token is HttpOnly by design, and reading it here is exactly
        // what made the HttpOnly attribute meaningless.

        if (isConfigMutation(method, url)) {
            // Fall back to a single fetch when no version was captured yet (e.g. the page
            // initialised before the token was restored). A version captured at page load
            // is deliberately kept — that is what makes a stale write detectable.
            if (configVersion == null) await window.DashboardApi.loadConfigVersion();
            if (configVersion != null) requestHeaders['X-Config-Version'] = String(configVersion);
        }

        const fetchOptions = {
            method,
            headers: requestHeaders,
            signal: AbortSignal.timeout(timeout)
        };

        if (body) {
            fetchOptions.body = typeof body === 'string' ? body : JSON.stringify(body);
        }

        // Notify global loading indicator (begin/end paired even on error).
        if (!silent && window.DashboardLoading) window.DashboardLoading.begin();

        try {
            const response = await fetch(fullUrl, fetchOptions);

            if (response.status === 401) {
                this.handleAuthError();
                throw new Error('Unauthorized');
            }

            if (response.status >= 400) {
                let errMsg = `Request failed: ${response.status}`;
                let errReason = null;
                try {
                    const errBody = await response.json();
                    errMsg = errBody.title || errBody.message || errBody.detail || errMsg;
                    // A refusal by role is not a failure of the request, it is a fact about the
                    // account. Say so in the reader's language instead of forwarding the server's
                    // English sentence to someone whose UI is Chinese.
                    errReason = errBody.reason || null;
                    // If there are validation errors, include them
                    if (errBody.errors) {
                        const details = Object.entries(errBody.errors)
                            .map(([k, v]) => `${k}: ${Array.isArray(v) ? v.join(', ') : v}`)
                            .join('; ');
                        if (details) errMsg = details;
                    }
                } catch (_) { /* use default message */ }
                if (errReason) errMsg = describeDenial(errReason) || errMsg;
                throw new Error(errMsg);
            }

            if (response.status >= 500) {
                throw new Error(`Server error: ${response.status}`);
            }

            if (isConfigMutation(method, url) && response.ok) {
                // Keep the local version in step with the server. Failures here must never
                // fail the user's save, hence the fire-and-forget.
                setTimeout(() => window.DashboardApi.loadConfigVersion(), 0);
            }

            if (parseJson && response.status !== 204) {
                const data = await response.json();

                // Unwrap { code: 200, data: ... } response format
                if (data && typeof data === 'object' && 'code' in data) {
                    if (data.code >= 200 && data.code < 300) {
                        return data.data !== undefined ? data.data : data;
                    } else if (data.code === 401) {
                        this.handleAuthError();
                        throw new Error(data.message || 'Unauthorized');
                    } else {
                        throw new Error(data.message || `API error: ${data.code}`);
                    }
                }

                // Fallback: return data directly if no code field
                return data;
            }

            return response;

        } catch (error) {
            if (error.name === 'AbortError') {
                throw new Error('Request timeout');
            }
            throw error;
        } finally {
            if (!silent && window.DashboardLoading) window.DashboardLoading.end();
        }
    };

    window.DashboardApi.get = function(url, params, options = {}) {
        if (params) {
            // Strip null/undefined values so they never become the string "undefined"/"null" in the query string.
            const cleaned = {};
            for (const key of Object.keys(params)) {
                const v = params[key];
                if (v != null && v !== undefined && v !== '') {
                    cleaned[key] = v;
                }
            }
            const queryString = new URLSearchParams(cleaned).toString();
            url = queryString ? `${url}?${queryString}` : url;
        }
        return this.request(url, { method: 'GET', ...options });
    };

    window.DashboardApi.post = function(url, body, options = {}) {
        return this.request(url, { method: 'POST', body, ...options });
    };

    window.DashboardApi.put = function(url, body, options = {}) {
        return this.request(url, { method: 'PUT', body, ...options });
    };

    window.DashboardApi.delete = function(url, bodyOrOptions, options = {}) {
        if (bodyOrOptions && typeof bodyOrOptions === 'object' && !bodyOrOptions.method && !bodyOrOptions.headers) {
            return this.request(url, { method: 'DELETE', body: bodyOrOptions, ...options });
        }
        return this.request(url, { method: 'DELETE', ...bodyOrOptions, ...options });
    };

    window.DashboardApi.download = async function(url, filename, options = {}) {
        try {
            const response = await this.request(url, {
                parseJson: false,
                requireAuth: true,
                ...options
            });

            const blob = await response.blob();
            const blobUrl = window.URL.createObjectURL(blob);
            
            const a = document.createElement('a');
            a.href = blobUrl;
            a.download = filename || 'download';
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            window.URL.revokeObjectURL(blobUrl);

            return true;
        } catch (error) {
            console.error('[API] Download failed:', error);
            throw error;
        }
    };

    window.DashboardApi.upload = async function(url, file, options = {}) {
        const formData = new FormData();
        formData.append('file', file);

        return this.request(url, {
            method: 'POST',
            body: formData,
            headers: {}, // Let browser set Content-Type for FormData
            ...options
        });
    };

    window.DashboardApi.handleAuthError = function() {
        localStorage.removeItem('dashboard_token');
        
        // Redirect to login if not already there
        if (!window.location.pathname.includes('/login')) {
            window.location.href = `${config.baseUrl}/login`;
        }
    };

    window.DashboardApi.handleError = function(error, showMessage = true) {
        console.error('[API] Error:', error);
        
        if (showMessage && window.DashboardModals) {
            window.DashboardModals.showError(error.message || __('api.requestFailed'));
        }
        
        return error;
    };

    window.DashboardApi.endpoints = {
        // Info
        getInfo: () => DashboardApi.get('/api/info'),

        // Clusters (read-only list; CRUD via /api/config/*)
        getClusters: () => DashboardApi.get('/api/clusters'),

        // Routes (read-only list; CRUD via /api/config/*)
        getRoutes: () => DashboardApi.get('/api/routes'),

        // Logs
        getLogs: (count = 100) => DashboardApi.get('/api/logs', { count }),
        clearLogs: () => DashboardApi.delete('/api/logs'),
        getLogHistory: (params) => DashboardApi.get('/api/logs/history', params),
        getLogFilterOptions: () => DashboardApi.get('/api/logs/filter-options'),
        exportLogs: (params, filename) => {
            const cleaned = {};
            Object.keys(params || {}).forEach((key) => {
                const value = params[key];
                if (value != null && value !== '' && value !== false) cleaned[key] = value;
            });
            const query = new URLSearchParams(cleaned).toString();
            return DashboardApi.download(
                '/api/logs/export' + (query ? '?' + query : ''),
                filename,
                { timeout: 120000 } // a 100k-row export with bodies can outlast the 30s default
            );
        },
        getLogDetail: (id) => DashboardApi.get('/api/logs/detail/' + encodeURIComponent(id)),
        getLogStats: () => DashboardApi.get('/api/logs/stats'),
        getLogSettings: () => DashboardApi.get('/api/logs/settings'),
        updateLogSettings: (data) => DashboardApi.put('/api/logs/settings', data),
        resetLogSettings: () => DashboardApi.put('/api/logs/settings/reset', {}),
        getLogRestartRequired: () => DashboardApi.get('/api/logs/settings/restart-required'),

        // One-screen incident view
        getIncidentTrace: (traceId) => DashboardApi.get('/api/incidents/trace/' + encodeURIComponent(traceId)),
        getIncidentContext: (routeId, params) => DashboardApi.get('/api/incidents/' + encodeURIComponent(routeId) + '/context', params),
        getIncidentCorrelation: (params) => DashboardApi.get('/api/incidents/correlation', params),

        // Troubleshooting archives
        getArchives: (params) => DashboardApi.get('/api/archives', params),
        getArchive: (id) => DashboardApi.get('/api/archives/' + encodeURIComponent(id)),
        createArchive: (data) => DashboardApi.post('/api/archives', data),
        updateArchive: (id, data) => DashboardApi.put('/api/archives/' + encodeURIComponent(id), data),
        deleteArchive: (id) => DashboardApi.delete('/api/archives/' + encodeURIComponent(id)),
        recheckArchive: (id) => DashboardApi.post('/api/archives/' + encodeURIComponent(id) + '/recheck', {}),
        exportArchive: (id, format) => DashboardApi.download(
            '/api/archives/' + encodeURIComponent(id) + '/export?format=' + (format || 'markdown'),
            'archive-' + id + '.' + (format === 'json' ? 'json' : 'md'),
            { timeout: 120000 }
        ),

        // Statistics (aggregated from proxy log store)
        getStats: () => DashboardApi.get('/api/traffic/stats'),

        // Config History
        getHistory: () => DashboardApi.get('/api/config/history'),
        clearConfigHistory: () => DashboardApi.delete('/api/config/history'),
        rollback: (versionId) => DashboardApi.post(`/api/config/rollback/${versionId}`),
        createSnapshot: (description) => DashboardApi.post('/api/config/snapshot', { description }),

        // Auth
        login: (credentials) => DashboardApi.post('/login', credentials, { requireAuth: false }),
        getAuthStatus: () => DashboardApi.get('/api/auth/status'),

        // Configuration Management (Phase 6)
        exportConfig: () => DashboardApi.get('/api/config/export'),
        importConfig: (config) => DashboardApi.post('/api/config/import', config),
        saveCluster: (clusterId, config) => DashboardApi.put(`/api/config/clusters/${clusterId}`, config),
        deleteClusterConfig: (clusterId) => DashboardApi.delete(`/api/config/clusters/${clusterId}`),
        renameCluster: (oldClusterId, config) => DashboardApi.put(`/api/config/clusters/${oldClusterId}/rename`, config),
        saveRoute: (routeId, config) => DashboardApi.put(`/api/config/routes/${routeId}`, config),
        deleteRouteConfig: (routeId) => DashboardApi.delete(`/api/config/routes/${routeId}`),
        setRouteEnabled: (routeId, enabled) => DashboardApi.put(`/api/config/routes/${routeId}/enabled`, { enabled }),
        getConfigHistory: () => DashboardApi.get('/api/config/history'),
        rollbackConfig: (versionId) => DashboardApi.post(`/api/config/rollback/${versionId}`),
        validateConfig: (config) => DashboardApi.post('/api/config/validate', config),
        createConfigPlan: (payload) => DashboardApi.post('/api/config/plan', payload),
        getConfigPlan: (planId) => DashboardApi.get('/api/config/plan/' + encodeURIComponent(planId)),
        applyConfigPlan: (planId, expectedVersion) => DashboardApi.post(
            '/api/config/plan/' + encodeURIComponent(planId) + '/apply',
            { expectedVersion: expectedVersion }
        ),

        // Proxy config apply-error capture (read-only; feeds the overview banner + list page markers)
        getProxyConfigErrors: (params, options) => DashboardApi.get('/api/config/apply-errors', params, options),

        // Batch operations (atomic: one lock + one persist + one publish per call)
        batchDeleteClusters: (clusterIds) => DashboardApi.post('/api/config/clusters/batch-delete', { clusterIds }),
        batchDeleteRoutes: (routeIds, removeOrphanedClusters) => DashboardApi.post('/api/config/routes/batch-delete', { routeIds, removeOrphanedClusters: !!removeOrphanedClusters }),
        batchSetRoutesEnabled: (routeIds, enabled) => DashboardApi.post('/api/config/routes/batch-enabled', { routeIds, enabled: !!enabled }),

        // Audit Logs
        getAuditLogs: (page, pageSize, action) => DashboardApi.get('/api/audit-logs', { page: page || 1, pageSize: pageSize || 100, action: action || '' }),

        // Circuit Breaker
        getCircuitBreakerStatus: () => DashboardApi.get('/api/circuit-breaker/status'),
        // Thresholds per cluster, including clusters that have not carried traffic yet —
        // the status endpoint only reports circuits that have actually been evaluated.
        getCircuitBreakerConfig: () => DashboardApi.get('/api/circuit-breaker/config'),
        resetCircuitBreakers: () => DashboardApi.post('/api/circuit-breaker/reset', {}),

        // Plugins
        getPlugins: () => DashboardApi.get('/api/plugins'),
        getPlugin: (id) => DashboardApi.get('/api/plugins/' + id),
        togglePlugin: (id, enabled) => DashboardApi.post('/api/plugins/' + id + '/toggle', { enabled }),
        resetPlugins: () => DashboardApi.post('/api/plugins/reset'),
        installPlugin: (sourceDirectory) => DashboardApi.post('/api/plugins/install', { sourceDirectory }),
        uninstallPlugin: (pluginId) => DashboardApi.delete('/api/plugins/' + pluginId),
        upgradePlugin: (pluginId, sourceDirectory) => DashboardApi.post('/api/plugins/' + pluginId + '/upgrade', { sourceDirectory }),

        // Plugin Bindings
        getBindings: (scope, scopeId) => DashboardApi.get('/api/plugin-bindings', { scope, scopeId }),
        createBinding: (data) => DashboardApi.post('/api/plugin-bindings', data),
        updateBinding: (id, data) => DashboardApi.put('/api/plugin-bindings/' + id, data),
        deleteBinding: (id) => DashboardApi.delete('/api/plugin-bindings/' + id),
        // Batch plugin binding operations (atomic: one snapshot compile + one runtime domain prep + one publish)
        batchCreateBindings: (data) => DashboardApi.post('/api/plugin-bindings/batch-create', data),
        batchCreateMultipleBindings: (data) => DashboardApi.post('/api/plugin-bindings/batch-create-multi', data),
        batchSetBindingsEnabled: (bindingIds, enabled) => DashboardApi.post('/api/plugin-bindings/batch-enabled', { bindingIds, enabled: !!enabled }),
        batchDeleteBindings: (bindingIds) => DashboardApi.post('/api/plugin-bindings/batch-delete', { bindingIds }),
        getInstalledPlugins: () => DashboardApi.get('/api/plugin-bindings/plugins'),

        // Strategy Presets
        getPresets: (pluginId) => DashboardApi.get('/api/presets', { pluginId }),
        getPreset: (id) => DashboardApi.get('/api/presets/' + id),
        savePreset: (data) => DashboardApi.post('/api/presets', data),
        deletePreset: (id) => DashboardApi.delete('/api/presets/' + id),
        applyPreset: (id, bindingId) => DashboardApi.post('/api/presets/' + id + '/apply', { bindingId }),


        // Operations (Enhanced Dashboard)
        getTrafficData: (minutes) => DashboardApi.get('/api/traffic/stats', { minutes }),

        // Config Snapshot & Diff
        configDiff: (versionId) => DashboardApi.get('/api/config/diff/' + versionId),

        // Database Download
        downloadDatabase: () => DashboardApi.download('/api/settings/database', 'gateway-store.db'),
        backupDatabase: () => DashboardApi.download('/api/settings/database/backup', 'gateway-store-backup.db'),

        // Overview snapshot (HTTP fallback for the SignalR push)
        getOverviewSnapshot: () => DashboardApi.get('/api/overview/snapshot'),

        // Webhook notifications (platform endpoints + event subscriptions + delivery history)
        getWebhookSettings: () => DashboardApi.get('/api/webhook/settings'),
        saveWebhookSettings: (data) => DashboardApi.post('/api/webhook/settings', data),
        saveWebhookPlatform: (data) => DashboardApi.post('/api/webhook/platform', data),
        testWebhook: (data) => DashboardApi.post('/api/webhook/test', data),
        getWebhookHistory: (limit) => DashboardApi.get('/api/webhook/history', { limit: limit || 200 }),
        clearWebhookHistory: () => DashboardApi.delete('/api/webhook/history'),
        clearWebhookCooldown: () => DashboardApi.post('/api/webhook/cooldown/clear', {}),

        // Plugin Resource Monitor
        getPluginResources: () => DashboardApi.get('/api/plugin-resources'),
        getPluginResource: (pluginId) => DashboardApi.get('/api/plugin-resources/' + encodeURIComponent(pluginId)),
        getPluginResourceTotals: () => DashboardApi.get('/api/plugin-resources/totals')
    };

    // Aliases: expose top-level convenience methods (used by page-level JS)
    window.DashboardApi.getRoutes = () => DashboardApi.endpoints.getRoutes();
    window.DashboardApi.getClusters = () => DashboardApi.endpoints.getClusters();
    window.DashboardApi.getCircuitBreakerStatus = () => DashboardApi.endpoints.getCircuitBreakerStatus();
    window.DashboardApi.getCircuitBreakerConfig = () => DashboardApi.endpoints.getCircuitBreakerConfig();
    window.DashboardApi.resetCircuitBreakers = () => DashboardApi.endpoints.resetCircuitBreakers();
    window.DashboardApi.getPlugins = () => DashboardApi.endpoints.getPlugins();
    window.DashboardApi.getPlugin = (id) => DashboardApi.endpoints.getPlugin(id);
    window.DashboardApi.togglePlugin = (id, enabled) => DashboardApi.endpoints.togglePlugin(id, enabled);
    window.DashboardApi.resetPlugins = () => DashboardApi.endpoints.resetPlugins();
    window.DashboardApi.installPlugin = (sourceDirectory) => DashboardApi.endpoints.installPlugin(sourceDirectory);
    window.DashboardApi.uninstallPlugin = (pluginId) => DashboardApi.endpoints.uninstallPlugin(pluginId);
    window.DashboardApi.upgradePlugin = (pluginId, sourceDirectory) => DashboardApi.endpoints.upgradePlugin(pluginId, sourceDirectory);
    window.DashboardApi.getBindings = (scope, scopeId) => DashboardApi.endpoints.getBindings(scope, scopeId);
    window.DashboardApi.getPluginBindings = async (pluginId, scope) => {
        const bindings = await DashboardApi.endpoints.getBindings();
        const scopeValue = scope === 'Route' ? 1 : scope === 'Cluster' ? 2 : scope;
        return (Array.isArray(bindings) ? bindings : []).filter(binding =>
            binding.pluginId === pluginId && (!scope || binding.scope === scope || binding.scope === scopeValue));
    };
    window.DashboardApi.getTrafficData = (minutes) => DashboardApi.endpoints.getTrafficData(minutes);
    window.DashboardApi.createBinding = (data) => DashboardApi.endpoints.createBinding(data);
    window.DashboardApi.updateBinding = (id, data) => DashboardApi.endpoints.updateBinding(id, data);
    window.DashboardApi.deleteBinding = (id) => DashboardApi.endpoints.deleteBinding(id);
    window.DashboardApi.getPresets = (pluginId) => DashboardApi.endpoints.getPresets(pluginId);
    window.DashboardApi.getPluginResources = () => DashboardApi.endpoints.getPluginResources();
    window.DashboardApi.getPluginResource = (pluginId) => DashboardApi.endpoints.getPluginResource(pluginId);
    window.DashboardApi.getPluginResourceTotals = () => DashboardApi.endpoints.getPluginResourceTotals();
    window.DashboardApi.savePreset = (data) => DashboardApi.endpoints.savePreset(data);
    window.DashboardApi.deletePreset = (id) => DashboardApi.endpoints.deletePreset(id);
    window.DashboardApi.applyPreset = (id, bindingId) => DashboardApi.endpoints.applyPreset(id, bindingId);

})();
