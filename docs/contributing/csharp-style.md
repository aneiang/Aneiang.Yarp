# C# 代码规范（Aneiang.Yarp）

这份规范适用于 `src/`、`tests/`、`samples/`、`templates/` 下所有手写 C# 代码。目标是让代码读起来像一个人写的、像正经 C# 项目，而不是生成的草稿。

## 1. 格式化：CSharpier，无例外

- 格式化器是 [CSharpier](https://csharpier.com/)，版本锁定在仓库根的 `dotnet-tools.json`。
- 本地使用：

  ```bash
  dotnet tool restore          # clone 后一次
  dotnet csharpier format .    # 提交前
  dotnet csharpier check .     # 只读校验
  ```

- CI 在 `build-and-test` job 中强制 `dotnet csharpier check .`，未格式化的 PR 直接失败。
- `.csharpierignore` 排除第三方资源（`wwwroot/`）、Razor 视图（`*.cshtml`）和构建产物。**不要**手工格式化这些文件。
- 不要为单个文件争论格式——格式化器说了算。

## 2. 注释：写 WHAT/WHY，不写设计日记

注释是给维护者的操作说明，不是思考过程的转录。以下写法**禁止**：

| 禁止 | 原因 | 改成 |
|---|---|---|
| `// Verified against exporter 1.15.3 ...` | 编造/易过期的版本号与"实测"口吻 | 陈述当前行为：`// The exporter does not append /v1/traces.` |
| `/// A startup filter rather than a plain app.Use call for one reason: ...` | 辩论腔、`for one reason`、`on purpose`、`deliberate(ly)`、`by design` | 一句结论 + 一句约束：`// Runs before anything reading RemoteIpAddress (WAF, rate limits).` |
| 大段 `<remarks>` 讲"最初版本如何、后来改成什么" | 设计演变史属于 ADR/CHANGELOG，不属于代码 | 压缩成 2-4 行的当前行为说明 |
| `// This class exists only to call it, so that "did it roll back?" can be answered by a unit test...` | 自言自语式动机旁白 | `// Scheduling only; decision logic is in TickAsync and unit-tested directly.` |

保留的注释必须是以下之一：

- **契约**：这个类型/方法不可显然的约定（`IStartupFilter` 的执行时机、nullable 契约）。
- **约束**：改动会破坏什么（安全边界、顺序依赖、协议限制）。
- **公有 API 文档**：`<summary>` 一句说清用途；配置表用 `<list>`；示例用 `<example>`。

经验法则：`/// <remarks>` 超过 10 行就该怀疑是不是在写文章。真正复杂的决策写进 `docs/adr/`，代码里只留一句指向它的链接。

## 3. 命名：一个概念一个名字

- 不要同一概念多种叫法。现存反例（待收敛）：`ConfigurationGuard` / `ConfigurationValidator` / `ConfigurationValidatorGuard` / `PermissiveConfigurationGuard` —— 新代码统一用 `ConfigurationGuard`，其余逐步重命名。
- `*Service` / `*Helper` / `*Manager` / `*Provider` 只在确实承担对应职责时使用；只有一两个方法的静态工具类不要叫 `Manager`。
- 布尔变量用 `is` / `has` / `can` 前缀（`isNew`、`hasRoute`），不要 `flag`、`result`。
- 方法名用动词（`TryAddRoute`、`ResolvePrincipal`），不要用名词当方法名。

## 4. Nullable 与防御性代码

- 项目已开启 nullable；信任契约，不要对不可为 null 的值层层 `?? fallback`。
  - 坏：`root?.Status ?? gatewaySpan?.Status ?? "unset"`
  - 好：在入口处校验一次，后续直接解引用。
- `Try*` 方法返回 `bool` + `out` 值，不要返回语义不符的结果类型（现存反例：`TryAddClusterConfig` 返回 `RouteOperationResult`，待修）。
- `catch (OperationCanceledException) { }` 只在确实是主动取消时吞掉，其他异常至少记日志。

## 5. 集合与语法

- 用现代 C# 写法，并与邻近代码保持一致：
  - 集合/字典：`[]` / `["k"] = v` 集合表达式，而不是 `new List<T>()` + 反复 `Add`。
  - 字符串：插值 `$"..."`，不要 `string.Format`。
  - `var` 用于局部变量类型显然时；类型不明显时写显式类型。
- 一个文件一个类；用 partial class 按职责拆文件，**不要**用 `#region` 把巨型文件切成假模块（参见 `DashboardServiceCollectionExtensions` 的拆分）。

## 6. 不许做的事

- 不要在注释里写版本号、"实测过"、"故意这样"（on purpose / deliberate / by design）。
- 不要提交未格式化的代码。
- 不要新增 800 行以上的单文件；超过就拆。
- 不要把设计史写进 `<remarks>`。
