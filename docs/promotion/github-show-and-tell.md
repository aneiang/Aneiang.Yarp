# GitHub 推广文案

用途：GitHub Discussions → Show and tell。发布前需用户确认。仓库：`github.com/aneiang/Aneiang.Yarp`。

---

## 英文版（GitHub 首选）

**Title**

> Aneiang.Yarp: a dashboard, WAF and plugins on top of YARP

**Body**

YARP itself has no management UI. If you want to change a route, you edit JSON and restart. I got tired of that, so I built Aneiang.Yarp — a set of NuGet packages on top of YARP 2.3.0. It is not a fork; YARP stays patchable and upgradeable.

What you get:

- Visual dashboard — routes, clusters, plugins and logs in one place; every change is snapshotted and reversible
- 11 built-in plugins — compression, rate limiting, service discovery, notifications, and an AI ops assistant
- WAF with rules as cards instead of hand-written JSON
- One-line client auto-registration, HTTP and gRPC
- 2FA, RBAC, audit log, IP-isolated load balancing
- New in 2.3.0.42: endpoint and service monitoring — slow endpoints tagged persistent / occasional, 12-hour availability timeline per cluster

Docs: https://yarp.aneiang.com/docs/index.html#overview
Live demo: https://yarp-test.aneiang.com/aneiang (`admin` / `demo123`)
NuGet: https://www.nuget.org/packages/Aneiang.Yarp
License: MIT

Try it, and tell me what's missing. Issues and discussions are open.

---

## 中文版（备用）

**标题**

> 给 YARP 配了个后台：路由、WAF、插件直接在网页上改

**正文**

YARP 本身没有管理界面。改一条路由要动 JSON 再重启，用久了挺烦。所以做了 Aneiang.Yarp —— 一套基于 YARP 2.3.0 的 NuGet 包，不是 fork，YARP 照常升级。

有什么：

- 可视化后台：路由、集群、插件、日志一屏管理，每次改动都有快照可回滚
- 11 个内置插件：压缩、限流、服务发现、通知，还有 AI 运维助手
- WAF 规则用卡片配，不写正则
- 客户端一行命令自注册，支持 HTTP 和 gRPC
- 两步验证、角色权限、审计日志、IP 隔离负载均衡
- 2.3.0.42 新增：接口和服务监控 —— 慢接口标「长期慢 / 偶发慢」，按集群看 12 小时可用性时间线

文档：https://yarp.aneiang.com/docs/index.html#overview
在线演示：https://yarp-test.aneiang.com/aneiang (`admin` / `demo123`)
NuGet：https://www.nuget.org/packages/Aneiang.Yarp
协议：MIT

欢迎试，也欢迎吐槽。Issue 和 Discussion 都开着。

---

## 发布注意

- GitHub Discussions 需先确认仓库已开启 Discussions。
- 不要把「欢迎 star」写进正文；CTA 用「试一下 + 提 Issue」。
- 图片可选：附 `docs/overview.png` 一张即可，不要堆图。
