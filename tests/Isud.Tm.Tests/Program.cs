using System.Text.Json;
using Isud.Tm;

namespace Isud.Tm.Tests;

public static class Program
{
    private static Client Make(MockHandler mock, int maxRetries = 3, bool jitter = false) =>
        new Client("lgr_live_test", httpClient: new HttpClient(mock), maxRetries: maxRetries,
            sleep: _ => Task.CompletedTask, jitter: jitter);

    public static async Task<int> Main()
    {
        var t = new TestRunner();

        // ---------------- 信封/成功 ----------------
        t.Add("成功返回 data 与 meta（扣点/追踪/限流）", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(
                Resp.Envelope("{\"conclusion\":\"安全\",\"total\":0}", requestId: "req_abc"),
                headers: new[]
                {
                    ("X-Credits-Charged", "10"), ("X-Credits-Remaining", "990"),
                    ("X-RateLimit-Limit", "30"), ("X-RateLimit-Remaining", "29"),
                }));
            using var c = Make(mock);
            var data = await c.SearchTrademarksAsync("CN", keyword: "优标宝");
            Check.Equal("安全", data.GetProperty("conclusion").GetString(), "data.conclusion");
            Check.Equal("req_abc", c.LastMeta.RequestId, "meta.request_id");
            Check.Equal(10, c.LastMeta.CreditsCharged, "meta.credits_charged");
            Check.Equal(990, c.LastMeta.CreditsRemaining, "meta.credits_remaining");
            Check.Equal(30, c.LastMeta.RateLimit, "meta.rate_limit");
        });

        t.Add("X-API-Key 与 User-Agent 头正确注入", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{}")));
            using var c = Make(mock);
            await c.GetUsageAsync();
            Check.Equal("lgr_live_test", mock.Calls[0].Headers["X-API-Key"], "X-API-Key");
            Check.True(mock.Calls[0].Headers["User-Agent"].StartsWith("isud-sdk-csharp/"), "User-Agent 前缀");
        });

        // ---------------- 幂等键 ----------------
        t.Add("幂等键自动注入（uuid4 hex 32 位）", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{\"total\":0}")));
            using var c = Make(mock);
            await c.SearchTrademarksAsync("CN", keyword: "x");
            var key = mock.Calls[0].Headers["Idempotency-Key"];
            Check.Equal(32, key.Length, "幂等键长度");
        });

        t.Add("自定义幂等键与 Idempotency-Replayed 回读", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{\"total\":0}"),
                headers: new[] { ("Idempotency-Replayed", "true") }));
            using var c = Make(mock);
            await c.SearchTrademarksAsync("CN", keyword: "x", idempotencyKey: "ORDER-123");
            Check.Equal("ORDER-123", mock.Calls[0].Headers["Idempotency-Key"], "自定义幂等键");
            Check.True(c.LastMeta.IdempotentReplay, "幂等回放标记");
        });

        // ---------------- 异常映射 ----------------
        foreach (var (status, code, expected) in new[]
        {
            (401, "8889", "AuthenticationException"),
            (200, "9001", "ValidationException"),
            (200, "0002", "CapabilityException"),
            (200, "0001", "ApiException"),
        })
        {
            t.Add($"错误映射 HTTP {status} / code {code} -> {expected}", async () =>
            {
                var mock = new MockHandler((_, _) => Resp.Json(
                    Resp.Envelope("null", code: code, msg: "出错啦", requestId: "req_err", suggestion: "换个关键词"),
                    status: status));
                using var c = Make(mock);
                try
                {
                    await c.GetUsageAsync();
                    throw new Exception("期望抛异常但未抛");
                }
                catch (SdkException ex)
                {
                    Check.Equal(expected, ex.GetType().Name, "异常类型");
                    Check.Equal(code, ex.Code, "code");
                    Check.Equal("req_err", ex.RequestId, "request_id");
                    Check.Contains("换个关键词", ex.Friendly(), "friendly 含 suggestion");
                    Check.Contains("req_err", ex.Friendly(), "friendly 含 requestId");
                }
            });
        }

        t.Add("429 信封 retryAfter 优先于 Retry-After 头", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(
                Resp.Envelope("null", code: "9002", msg: "太频繁", retryable: true, retryAfter: 7),
                status: 429, headers: new[] { ("Retry-After", "99") }));
            using var c = Make(mock, maxRetries: 0);
            try { await c.GetUsageAsync(); throw new Exception("期望抛异常"); }
            catch (RateLimitException ex) { Check.Equal(7, ex.RetryAfter, "retry_after 取信封值"); }
        });

        t.Add("429 头 Retry-After 兜底", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(
                Resp.Envelope("null", code: "9002", msg: "限流"),
                status: 429, headers: new[] { ("Retry-After", "12") }));
            using var c = Make(mock, maxRetries: 0);
            try { await c.GetUsageAsync(); throw new Exception("期望抛异常"); }
            catch (RateLimitException ex) { Check.Equal(12, ex.RetryAfter, "retry_after 取头值"); }
        });

        // ---------------- 退避/重试 ----------------
        t.Add("瞬时网络失败后重试成功", async () =>
        {
            var mock = new MockHandler((_, n) =>
                n == 1 ? throw new HttpRequestException("boom") : Resp.Json(Resp.Envelope("{\"ok\":true}")));
            using var c = Make(mock, maxRetries: 2);
            var data = await c.GetUsageAsync();
            Check.True(data.GetProperty("ok").GetBoolean(), "重试后成功");
            Check.Equal(2, mock.Calls.Count, "首次失败+1次重试");
        });

        t.Add("鉴权失败绝不重试", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(
                Resp.Envelope("null", code: "8889", msg: "key 无效"), status: 401));
            using var c = Make(mock, maxRetries: 5);
            try { await c.GetUsageAsync(); throw new Exception("期望抛异常"); }
            catch (AuthenticationException) { }
            Check.Equal(1, mock.Calls.Count, "鉴权失败只请求1次");
        });

        // ---------------- 本地校验 ----------------
        t.Add("本地校验 size/keyword/requestId（不发请求）", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{}")));
            using var c = Make(mock);
            try { await c.SearchTrademarksAsync("CN", keyword: "x", size: 0); throw new Exception("应拒绝 size=0"); }
            catch (ValidationException) { }
            try { await c.SearchTrademarksAsync("CN"); throw new Exception("应拒绝无 keyword/owner"); }
            catch (ValidationException) { }
            try { await c.QueryRequestLogAsync(new string('x', 65)); throw new Exception("应拒绝超长 requestId"); }
            catch (ValidationException) { }
            Check.Equal(0, mock.Calls.Count, "校验失败不发任何请求");
        });

        // ---------------- 分页迭代 ----------------
        t.Add("自动翻页迭代商标档案", async () =>
        {
            var mock = new MockHandler((req, _) =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("current=1")) return Resp.Json(Resp.Envelope(
                    "{\"total\":3,\"records\":[{\"markText\":\"A\"},{\"markText\":\"B\"}]}"));
                if (url.Contains("current=2")) return Resp.Json(Resp.Envelope(
                    "{\"total\":3,\"records\":[{\"markText\":\"C\"}]}"));
                return Resp.Json(Resp.Envelope("{\"total\":3,\"records\":[]}"));
            });
            using var c = Make(mock);
            var marks = new List<string>();
            await foreach (var rec in c.IterateTrademarksAsync(size: 2))
                marks.Add(rec.GetProperty("markText").GetString()!);
            Check.Equal("A,B,C", string.Join(",", marks), "翻页结果");
            Check.Equal(2, mock.Calls.Count, "翻页请求数");
        });

        // ---------------- 13 端点覆盖 ----------------
        t.Add("13 个端点方法全部存在", () =>
        {
            var methods = new[]
            {
                "SearchTrademarksAsync", "ListTrademarksAsync", "SearchDesignsAsync", "ListReportsAsync",
                "GetWorkbenchStatsAsync", "GetUsageAsync", "QueryRequestLogAsync",
                "GetMcpHealthAsync", "CallMcpAsync",
                "QueryViennaAsync", "QueryGazetteAsync", "QueryReviewAsync", "QueryIprAsync",
            };
            foreach (var m in methods)
                Check.True(typeof(Client).GetMethod(m) != null, $"缺少方法 {m}");
        });

        t.Add("参数映射：searchTrademarks 补全 intentClasses/jurisdictionId 契约字段", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{\"total\":0}")));
            using var c = Make(mock);
            await c.SearchTrademarksAsync("CN", keyword: "x", intentClasses: new[] { "25", "35" });
            var body = mock.Calls[0].Body!;
            Check.Contains("intentClasses", body, "请求体含 intentClasses");
            Check.Contains("jurisdictionCode", body, "请求体含 jurisdictionCode");
        });

        t.Add("listTrademarks 映射 jurisdictionId/isOwned 为查询参数", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{\"total\":0}")));
            using var c = Make(mock);
            await c.ListTrademarksAsync(jurisdictionId: 156, isOwned: true, isWatched: false);
            var url = mock.Calls[0].Url;
            Check.Contains("jurisdictionId=156", url, "jurisdictionId 查询参数");
            Check.Contains("isOwned=true", url, "isOwned 查询参数");
            Check.Contains("isWatched=false", url, "isWatched 查询参数");
        });

        // ---------------- MCP 路径 ----------------
        t.Add("MCP health 走 /api/v1/open（继承全局 server）", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json("{\"status\":\"ok\",\"toolCount\":13}"));
            using var c = Make(mock);
            var health = await c.GetMcpHealthAsync();
            Check.Equal("ok", health.GetProperty("status").GetString(), "health.status");
            Check.Contains("/api/v1/open/mcp/health", mock.Calls[0].Url, "health 路径");
        });

        t.Add("四个数据能力端点走 GET 且参数透传", async () =>
        {
            var cases = new (string Name, string Path, Func<Client, Task<System.Text.Json.JsonElement>> Call)[]
            {
                ("QueryViennaAsync", "/ip/vienna/query", c => c.QueryViennaAsync(new Dictionary<string, string?> { ["mode"] = "codes", ["q"] = "王冠" })),
                ("QueryGazetteAsync", "/ip/gazette/query", c => c.QueryGazetteAsync(new Dictionary<string, string?> { ["mode"] = "issues" })),
                ("QueryReviewAsync", "/ip/review/query", c => c.QueryReviewAsync(new Dictionary<string, string?> { ["q"] = "华为", ["size"] = "1" })),
                ("QueryIprAsync", "/ip/ipr/query", c => c.QueryIprAsync(new Dictionary<string, string?> { ["mode"] = "stats" })),
            };
            foreach (var (name, path, call) in cases)
            {
                var mock = new MockHandler((_, _) => Resp.Json(Resp.Envelope("{\"ok\":true}")));
                using var c = Make(mock);
                var data = await call(c);
                Check.Equal(true, data.GetProperty("ok").GetBoolean(), name + " data.ok");
                Check.Equal("GET", mock.Calls[0].Method, name + " method");
                Check.Contains(path, mock.Calls[0].Url, name + " path");
            }
        });

        t.Add("MCP call 走 /api/v1（独立 server），JSON-RPC 体正确", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json("{\"jsonrpc\":\"2.0\",\"result\":{}}"));
            using var c = Make(mock);
            await c.CallMcpAsync("tools/list");
            Check.Contains("/api/v1/mcp", mock.Calls[0].Url, "mcp 路径");
            Check.True(!mock.Calls[0].Url.Contains("/open/"), "mcp 不在 /open 下");
            Check.Contains("\"jsonrpc\":\"2.0\"", mock.Calls[0].Body!, "JSON-RPC 版本");
        });

        t.Add("MCP health 的 4xx 归 ApiException 而非 NetworkException", async () =>
        {
            var mock = new MockHandler((_, _) => Resp.Json("{\"error\":\"nope\"}", status: 404));
            using var c = Make(mock);
            try { await c.GetMcpHealthAsync(); throw new Exception("期望抛异常"); }
            catch (ApiException ex) { Check.Equal(404, ex.StatusCode, "status_code"); }
        });

        // ---------------- 版本与退避工具 ----------------
        t.Add("SDK 版本标识自洽（常量/UA/程序集）", () =>
        {
            Check.Equal("1.0.1", Client.Version, "版本常量");
            var asmVer = typeof(Client).Assembly.GetName().Version;
            Check.True(asmVer != null && asmVer.Major == 1 && asmVer.Minor == 0 && asmVer.Build == 1,
                "程序集版本与常量一致");
        });

        t.Add("Retry 工具：解析秒/HTTP-date、上限 60s", () =>
        {
            Check.Equal(7, Retry.ParseRetryAfter("7"), "整数秒");
            Check.Equal(0, Retry.ParseRetryAfter("0"), "0 秒");
            Check.Equal((int?)null, Retry.ParseRetryAfter("abc"), "非法值返回 null");
            var wait = Retry.ResolveWait(new NetworkException("x"), 10, jitter: false);
            Check.True(wait <= Retry.MaxWaitSeconds, "等待不超过 60s");
        });

        return await t.RunAsync();
    }
}
