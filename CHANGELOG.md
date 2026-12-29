English | [简体中文](CHANGELOG.zh-CN.md)

# Changelog

> Version format: `2.3.0` is the YARP version; the trailing number is this project's iteration.

## 2.3.0.43 (In development)

- One summary row per request: added `proxy_logs_requests` with background backfill; history search supports time windows, status codes, gateway / downstream error classification and exact TraceId lookup
- Unified error classification across logs, endpoint monitoring, service monitoring and deep links
- Diagnostic archives: server-computed snapshots of saved filters, with recheck and Markdown / JSON export
- Live log view switched to one row per request, showing request and response segments together
- Route-level `Timeout` / `TimeoutPolicy` support; timeouts now surface as 504 Gateway Timeout instead of 400
- Dashboard: restored Monaco `vs/` layout to fix worker loading and cluster completion; removed canary UI
- Under the hood: cloned config snapshot DTOs to prevent mutation of live config; added end-to-end smoke and timeout integration tests
- One-screen incident view: request rows now capture config version, instance and plugin chain; deterministic local root-cause hints, route baseline and deep links from logs, alerts, archives and monitors
- Configuration change plan: compile candidates before publishing with impact, 24h traffic share, findings and rollback plan; optimistic-lock apply and accurate rollback audit source
- Auto-mitigation: local 15s detect -> act -> verify -> restore loop with drain/restore/timeout actions, >=50% capacity, step and cooldown guards, Dry-Run by default
- Alert noise reduction: root-cause fingerprints, dependency suppression, 30s batch window, maintenance windows, 6-hour duty digest and notifications with incident deep links
- Configurable dashboard session cookie name (`Gateway:Dashboard:Auth:CookieName`) so multiple gateways on the same host keep independent logins

## 2.3.0.42

- Added endpoint monitoring: stats by actual request path, path parameters merged; slow endpoints tagged "persistent / occasional" instead of percentiles
- Added service monitoring: online / offline per cluster, 12-hour availability timeline, offline blocks link to logs
- Pagination on all monitor lists: 10 per page by default, switch between 10 / 20 / 50
- Three thresholds shared across both pages, changes apply immediately
- Under the hood: stats aggregated in the database instead of pulling raw logs into memory

## 2.3.0.41

- Added a change-password entry in the dashboard, no config file edits needed

## 2.3.0.40

Stable release. Everything after 2.3.0.30 is merged here, no more staggered drops.

**New features**

- Canary releases: weighted routing, pin specific users to the new version, auto-rollback on failure
- Tracing + Prometheus metrics + metric alerts, ready-to-use Grafana dashboards
- Environment isolation: dev / test / prod managed separately, promote to production in one click
- Three roles (read-only / operator / admin), per-user two-factor authentication
- Plugin marketplace: install, upgrade, uninstall online; plugin config pages generated automatically
- WAF rewritten: rule cards instead of regex
- Deploy with Docker / Helm / `dotnet new`
- Admin API docs page, call endpoints without reading source
- Fault injection: simulate latency, errors, and disconnects for drills

**Security**

- Encrypted database, login rate limiting, replay-resistant 2FA, JWT revocation, full audit trail on key operations
- Fixed WAF blocking file uploads and a batch of related issues

**Under the hood**

- Config writes validated up front, bad changes caught early; .NET 8/9/10 supported
- Fixed a bunch of "broken but silent" issues

## 2.3.0.30

Plugin architecture landed: plugin-driven menus, response compression, Redis distributed rate limiting, direct editing of native YARP JSON. Fixed known issues from the preview.

## 2.3.0.30-preview.1

Preview. Added compression plugin, Redis rate limiting plugin, form / JSON dual-mode editor, config apply failure alerts.

## 2.3.0.25

- Added AI ops assistant (manage the gateway in natural language), SignalR real-time push
- WAF and logging rewritten, UI internationalized
- Under the hood: config services split up, logs written in batches

## 2.3.0.24

- Dashboard supports full YARP advanced config
- Requests show up in the log page as soon as they arrive
- Under the hood: unified initialization across 16 pages

## 2.3.0.22

- Editing config in the dashboard no longer drops advanced properties
- Config import supports JSON comments and trailing commas
- Fixed duplicate port binding and other issues

## 2.3.0.21

- Multi-port listening + five startup modes, health check endpoint added
- Config hot reload (auto-rollback + snapshots on failure), two-factor authentication
- Under the hood: trimmed frontend assets, pages load much faster

## 2.3.0.20

- Added WAF, notifications / alerts, health check panel, circuit breaker / rate limit status page
- Database encryption with one-click download; clients support HTTP / gRPC dual-protocol registration
- Under the hood: storage split into independent modules

## 2.3.0.10

- Added audit log, client SDK
- Improved config rollback and log page

## 2.3.0.9

- HTTPS listening and registration

## 2.3.2.7

- Added IP-isolated load balancing: multiple clients share one route, traffic split by source IP

## 2.3.0.6 - 2.3.0.2

- Traditional host support, registration listener fixes, dashboard asset fixes
- Config import / export, multi-language, CDN switched to local assets

## 2.3.0

- First stable release: request log monitoring, log masking and sampling, WebSocket real-time push

## 2.0.0

- Initial release: visual dashboard, dynamic route config, config snapshots and rollback, four auth modes, MIT license

---

[GitHub](https://github.com/aneiang/Aneiang.Yarp) | [Gitee](https://gitee.com/aneiangsoft/aneiang-yarp)
