# Isud.Tm — 优标宝商标数据开放 API 的 .NET SDK

[![NuGet](https://img.shields.io/nuget/v/Isud.Tm.svg)](https://www.nuget.org/packages/Isud.Tm)
[![.NET 6.0+](https://img.shields.io/badge/.NET-6.0%2B-blue)](https://dotnet.microsoft.com/)

零第三方运行时依赖（仅用 BCL：`System.Net.Http` + `System.Text.Json`），契约驱动，与 Python / TypeScript / Go / Java / PHP SDK 行为一致。

## 安装

```bash
dotnet add package Isud.Tm
```

## 3 行跑通

```csharp
using Isud.Tm;
using var client = new Client(Environment.GetEnvironmentVariable("ISUD_API_KEY"));
var result = await client.SearchTrademarksAsync("CN", keyword: "优标宝");
Console.WriteLine(result.GetProperty("conclusion").GetString());
Console.WriteLine($"本次扣点: {client.LastMeta.CreditsCharged}");
```

设置密钥后运行：

```bash
export ISUD_API_KEY=lgr_live_xxx   # Windows: setx ISUD_API_KEY lgr_live_xxx
dotnet run
```

密钥在[控制台](https://app.isud.cn/)创建，注册即送调用次数。

## 能力面（9 端点，与 operationId 对齐）

| 方法 | operationId | HTTP |
|---|---|---|
| `SearchTrademarksAsync` | searchTrademarks | POST /ip/trademark/search |
| `ListTrademarksAsync` | listTrademarks | GET /ip/trademark/list |
| `IterateTrademarksAsync`（自动分页） | — | GET /ip/trademark/list |
| `SearchDesignsAsync` | searchDesigns | POST /ip/design/search |
| `ListReportsAsync` | listReports | GET /ip/report/list |
| `GetWorkbenchStatsAsync` | getWorkbenchStats | GET /ip/workbench/stats |
| `GetUsageAsync` | getOpenApiUsage | GET /ip/usage |
| `QueryRequestLogAsync` | queryRequestLog | GET /ip/requests |
| `GetMcpHealthAsync` | getMcpHealth | GET /mcp/health |
| `CallMcpAsync` | callMcp | POST /mcp |
| `QueryViennaAsync` | queryVienna | GET /ip/vienna/query（图形检索 VCL10 / 以图搜图） |
| `QueryGazetteAsync` | queryGazette | GET /ip/gazette/query（CN 公告 / 全球事件） |
| `QueryReviewAsync` | queryReview | GET /ip/review/query（CNIPA 评审文书 298 万） |
| `QueryIprAsync` | queryIpr | GET /ip/ipr/query（海关备案 12 万，可选接入） |

四个数据能力方法均为 GET、读类 1 点/次，接收 `IDictionary<string,string?>` 参数，返回原始 `data` JSON（结构随 `mode` 变化）：

```csharp
var codes = await client.QueryViennaAsync(new Dictionary<string, string?> { ["mode"] = "codes", ["q"] = "王冠" });
var docs  = await client.QueryReviewAsync(new Dictionary<string, string?> { ["q"] = "华为", ["size"] = "10" });
var filings = await client.QueryIprAsync(new Dictionary<string, string?> { ["q"] = "华为" });
```

> 注：`SearchTrademarksAsync` 除契约基础字段外，也暴露 `intentClasses`（意图分类号）；`ListTrademarksAsync` 暴露 `jurisdictionId`，与 `openapi.yaml` 完全一致。

## 设计保证（见 SDK-DESIGN.md）

- **信封解析**：`code=="0000"` 返回 `data`；每次调用都填 `LastMeta`（扣点/追踪/限流/幂等回放）。
- **异常体系**：`SdkException` 基类 + `AuthenticationException`(8889/401) / `RateLimitException`(9002/9003/429，带 `RetryAfter`) / `ValidationException`(9001) / `CapabilityException`(0002) / `ApiException`(0001) / `NetworkException`。映射优先级：先看 HTTP 码（401/429），再看信封 code。
- **退避**：信封 `retryAfter` > `Retry-After` 头 > 指数退避（`min(2^n,30)`，带抖动），单次等待上限 60s；只对 GET 与带幂等键的 POST 自动重试；`retryable=false` 绝不重试。
- **幂等键**：`SearchTrademarksAsync` / `SearchDesignsAsync` 自动生成 UUID4（去连字符），可用 `idempotencyKey` 传业务单号；长度 1~128 本地校验。
- **本地校验**：`size` 必须 1~100、商标检索 `keyword`/`owner` 至少一项、`requestId` ≤64，非法直接抛 `ValidationException` 且不发请求（避免无谓扣点）。
- **MCP base 分离**：`/mcp/health` 继承全局 `/api/v1/open`；`/mcp` JSON-RPC 主端点在 `/api/v1`。两者都正确。
- **开放枚举**：`status` / `riskLevel` 是 `string`，新增值不破坏兼容。

## 自定义

```csharp
using var http = new HttpClient(new MyHandler()) { Timeout = TimeSpan.FromSeconds(10) };
using var client = new Client("key", httpClient: http, maxRetries: 2);
```

- `baseUrl`：自定义信封端点根地址（默认 `https://app.isud.cn/api/v1/open`）。
- `sleep`：注入 `Func<double, Task>` 可在测试中避免真实等待。
- `jitter: false`：确定性退避（测试用）。

## 示例

- `examples/ConflictCheck`：近似商标排查（key 从环境变量读、信封解析、扣点回读）。
- `examples/BatchScreen`：批量风险筛查（幂等键、分页、用量查询）。

## 测试

```bash
dotnet run --project tests/Isud.Tm.Tests/Isud.Tm.Tests.csproj
# 22 项契约测试全绿（自建轻量 runner，零 NuGet 测试依赖）
```

## License

MIT
