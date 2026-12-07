/**
 * Shared threshold settings for both monitor pages.
 * Saves through the monitor API and notifies the active page to reload.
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

    var MonitorSettingsModule = {
        initialized: false,
        settings: null,
        onSaved: null,

        init: function (onSaved) {
            if (this.initialized) return;
            this.initialized = true;
            this.onSaved = typeof onSaved === 'function' ? onSaved : null;
            window.MonitorSettingsModule = this;

            var saveBtn = document.getElementById('monitor-setting-save');
            if (saveBtn) {
                var self = this;
                saveBtn.addEventListener('click', function () { self.save(); });
            }
            this.load();
        },

        load: async function () {
            try {
                var s = await window.DashboardApi.get('/api/monitor/settings') || {};
                this.settings = s;
                this.setInput('setting-slow-ms', s.slowThresholdMs);
                this.setInput('setting-502-threshold', s.offline502Threshold);
                this.setInput('setting-bucket-min', s.bucketMinutes);
                document.dispatchEvent(new CustomEvent('monitor:settings-loaded', {
                    detail: s
                }));
            } catch (e) {
                console.error('[MonitorSettings] load failed:', e);
            }
        },

        setInput: function (id, value) {
            var el = document.getElementById(id);
            if (el && value != null) el.value = value;
        },

        value: function (id, fallback) {
            var el = document.getElementById(id);
            var n = parseInt((el || {}).value, 10);
            return isNaN(n) ? fallback : n;
        },

        save: async function () {
            var payload = {
                slowThresholdMs: this.value('setting-slow-ms', 2000),
                offline502Threshold: this.value('setting-502-threshold', 3),
                timelineHours: 12,
                bucketMinutes: this.value('setting-bucket-min', 5)
            };
            var btn = document.getElementById('monitor-setting-save');
            if (btn) btn.disabled = true;
            try {
                await window.DashboardApi.put('/api/monitor/settings', payload);
                this.settings = payload;
                document.dispatchEvent(new CustomEvent('monitor:settings-saved', {
                    detail: payload
                }));
                if (this.onSaved) await this.onSaved();
                if (window.DashboardDOM && window.DashboardDOM.showMessage) {
                    window.DashboardDOM.showMessage(
                        t('设置已保存', 'Settings saved'), 'success'
                    );
                }
            } catch (e) {
                console.error('[MonitorSettings] save failed:', e);
                if (window.DashboardDOM && window.DashboardDOM.showMessage) {
                    window.DashboardDOM.showMessage(
                        t('保存失败', 'Save failed'), 'error'
                    );
                }
            } finally {
                if (btn) btn.disabled = false;
            }
        }
    };

    window.MonitorSettingsModule = MonitorSettingsModule;
})();
