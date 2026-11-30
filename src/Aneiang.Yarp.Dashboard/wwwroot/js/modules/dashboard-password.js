/**
 * Password Change Module
 * Self-service password rotation on the Settings page ("Account Security" card).
 *
 * A successful change invalidates every JWT issued with the old password, including the one
 * attached to this session. The UI therefore signs the user out instead of pretending the
 * current session can keep working.
 */
(function() {
    'use strict';

    var PasswordModule = {
        state: { authMode: null, username: null, submitting: false },

        load: async function() {
            var container = document.getElementById('password-content');
            var badge = document.getElementById('password-status-badge');
            if (!container) return;

            try {
                var status = await window.DashboardApi.get('/api/auth/status');
                // MVC serialises this payload with a camelCase policy, so the fields arrive
                // as authMode/username. Accept the PascalCase spelling too in case a host
                // or an older build emits it — otherwise a pure casing mismatch would make
                // a perfectly valid JWT session claim "not applicable".
                this.state.authMode = status.AuthMode || status.authMode;
                this.state.username = status.Username || status.username;
                this.render(container, badge);
            } catch (error) {
                container.innerHTML = '<div class="alert alert-danger py-2 mb-0">' +
                    __('settings.password.loadFailed') + ': ' + this.esc(error.message || String(error)) + '</div>';
                if (badge) badge.textContent = __('common.loadFailed');
            }
        },

        // Only JWT deployments have a dashboard password. API-key and auth-off modes have
        // nothing to rotate here, so say so rather than showing a form that cannot work.
        isJwtMode: function() {
            return this.state.authMode === 'DefaultJwt' || this.state.authMode === 'CustomJwt';
        },

        render: function(container, badge) {
            if (!this.isJwtMode()) {
                if (badge) {
                    badge.className = 'badge bg-secondary';
                    badge.textContent = __('settings.password.notApplicable');
                }
                container.innerHTML = '<div class="alert alert-light border py-3 mb-0">' +
                    '<i class="bi bi-info-circle me-2"></i>' + __('settings.password.notApplicableDesc') + '</div>';
                return;
            }

            if (badge) {
                badge.className = 'badge bg-primary';
                badge.textContent = __('settings.password.available');
            }

            container.innerHTML =
                '<div class="alert alert-light border py-2 mb-3 small">' +
                    '<i class="bi bi-person-badge me-2"></i>' + __('settings.password.account') +
                    ': <strong>' + this.esc(this.state.username || '') + '</strong>' +
                '</div>' +
                '<form id="password-change-form" autocomplete="off">' +
                    '<div class="mb-3">' +
                        '<label class="form-label small fw-semibold" for="password-current">' + __('settings.password.current') + '</label>' +
                        '<input type="password" class="form-control" id="password-current" autocomplete="current-password" required />' +
                    '</div>' +
                    '<div class="mb-3">' +
                        '<label class="form-label small fw-semibold" for="password-new">' + __('settings.password.new') + '</label>' +
                        '<input type="password" class="form-control" id="password-new" autocomplete="new-password" required />' +
                        '<div class="form-text small" id="password-min-hint"></div>' +
                    '</div>' +
                    '<div class="mb-3">' +
                        '<label class="form-label small fw-semibold" for="password-confirm">' + __('settings.password.confirm') + '</label>' +
                        '<input type="password" class="form-control" id="password-confirm" autocomplete="new-password" required />' +
                    '</div>' +
                    '<div class="alert alert-warning py-2 small mb-3">' +
                        '<i class="bi bi-exclamation-triangle me-2"></i>' + __('settings.password.signOutNotice') +
                    '</div>' +
                    '<button type="submit" class="btn btn-primary btn-sm" id="password-change-btn">' +
                        '<i class="bi bi-key-fill me-1"></i>' + __('settings.password.changeBtn') +
                    '</button>' +
                '</form>';

            var form = document.getElementById('password-change-form');
            if (form) form.addEventListener('submit', this.submit.bind(this));
        },

        submit: async function(event) {
            event.preventDefault();
            if (this.state.submitting) return;

            var current = document.getElementById('password-current');
            var next = document.getElementById('password-new');
            var confirm = document.getElementById('password-confirm');

            if (!current || !next || !confirm) return;

            if (!current.value || !next.value || !confirm.value) {
                window.DashboardModals.showWarning(__('settings.password.fillAll'));
                return;
            }

            if (next.value !== confirm.value) {
                window.DashboardModals.showWarning(__('settings.password.mismatch'));
                confirm.focus();
                return;
            }

            var btn = document.getElementById('password-change-btn');
            try {
                this.state.submitting = true;
                if (btn) {
                    btn.disabled = true;
                    btn.innerHTML = '<span class="spinner-border spinner-border-sm me-1"></span>' + __('settings.saving');
                }

                await window.DashboardApi.post('/api/account/password', {
                    currentPassword: current.value,
                    newPassword: next.value,
                    confirmPassword: confirm.value
                });

                // The token used for this request is already stale, so a silent success would
                // leave the page in a state where the next click logs the user out anyway.
                window.DashboardModals.showSuccess(__('settings.password.changed'));
                var self = this;
                window.setTimeout(function() {
                    var base = (window.__dashboard && window.__dashboard.basePath) || '';
                    window.location.href = base + '/login';
                }, 1200);
            } catch (error) {
                window.DashboardModals.showError(__('settings.password.changeFailed') + ': ' + (error.message || error));
            } finally {
                this.state.submitting = false;
                if (btn) {
                    btn.disabled = false;
                    btn.innerHTML = '<i class="bi bi-key-fill me-1"></i>' + __('settings.password.changeBtn');
                }
            }
        },

        esc: function(value) {
            var div = document.createElement('div');
            div.textContent = value == null ? '' : String(value);
            return div.innerHTML;
        }
    };

    window.PasswordModule = PasswordModule;
})();
