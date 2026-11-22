using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Isud.Tm;

/// <summary>优标宝开放 API 客户端（.NET）。契约与行为见 SDK-DESIGN.md。</summary>
/// <example>
/// <code>
/// using var client = new Client(Environment.GetEnvironmentVariable("ISUD_API_KEY"));
/// var result = await client.SearchTrademarksAsync("CN", keyword: "优标宝");
/// Console.WriteLine(client.LastMeta.CreditsCharged);
/// </code>
/// </example>
public sealed class Client : IDisposable
{
    /// <summary>公网主入口（信封端点）。</summary>
    public const string DefaultBaseUrl = "https://app.isud.cn/api/v1/open";
    /// <summary>MCP JSON-RPC 主端点挂在 /api/v1，不在 /open 下；但 /mcp/health 继承全局 /open。</summary>
    public const string McpBaseUrl = "https://app.isud.cn/api/v1";
    /// <summary>SDK 版本标识，随包版本同步。</summary>
    public const string Version = "1.0.1";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly int _maxRetries;
    private readonly Func<double, Task> _sleep;
    private readonly bool _jitter;

    /// <summary>最近一次调用的响应元数据（扣点/追踪/限流）。</summary>
    public ResponseMeta LastMeta { get; private set; } = new();

    /// <summary>
    /// 构造客户端。api_key 传 null 时从环境变量 ISUD_API_KEY 读取。
    /// </summary>
    /// <param name="apiKey">API 密钥；为空则读环境变量 ISUD_API_KEY。</param>
    /// <param name="baseUrl">信封端点根地址，默认 <see cref="DefaultBaseUrl"/>。</param>
    /// <param name="timeout">请求超时（秒），默认 30。</param>
    /// <param name="maxRetries">最大重试次数（不含首次），默认 3。</param>
    /// <param name="httpClient">可选：外部注入的 HttpClient（用于自定义 handler / 连接池 / 测试）。</param>
    /// <param name="sleep">可选：注入的休眠函数（测试用，避免真实等待）。</param>
    /// <param name="jitter">退避是否加抖动，默认 true；测试可设 false 得确定性退避。</param>
    public Client(
        string? apiKey = null,
        string baseUrl = DefaultBaseUrl,
        double timeout = 30.0,
        int maxRetries = 3,
        HttpClient? httpClient = null,
        Func<double, Task>? sleep = null,
        bool jitter = true)
    {
        var key = !string.IsNullOrWhiteSpace(apiKey)
            ? apiKey
            : Environment.GetEnvironmentVariable("ISUD_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
            throw new ValidationException("缺少 API 密钥：请传入 apiKey 或设置环境变量 ISUD_API_KEY。密钥在控制台创建（注册即送调用次数）。");

        if (maxRetries < 0) throw new ValidationException("maxRetries 不能为负数。");

        _maxRetries = maxRetries;
        BaseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _sleep = sleep ?? (s => Task.Delay(TimeSpan.FromSeconds(s)));
        _jitter = jitter;

        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttp = false;
            EnsureDefaultHeaders(_http, key!);
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeout) };
            _ownsHttp = true;
            EnsureDefaultHeaders(_http, key!);
        }
    }

    /// <summary>信封端点根地址。</summary>
    public string BaseUrl { get; }

    private static void EnsureDefaultHeaders(HttpClient http, string key)
    {
        http.DefaultRequestHeaders.Remove("X-API-Key");
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        http.DefaultRequestHeaders.Remove("User-Agent");
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"isud-sdk-csharp/{Version}");
        http.DefaultRequestHeaders.Accept.Clear();
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // ------------------------------------------------------------------ //
    // 内部：元数据 / 请求管线
    // ------------------------------------------------------------------ //
    private static int? HeaderInt(HttpResponseMessage resp, string name)
    {
        if (resp.Headers.TryGetValues(name, out var vals) &&
            int.TryParse(vals.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n;
        return null;
    }

    private static string? HeaderString(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var vals) ? vals.FirstOrDefault() : null;

    private static ResponseMeta BuildMeta(HttpResponseMessage resp, JsonElement envelope)
    {
        var rid = ReadString(envelope, "requestId") ?? HeaderString(resp, "X-Request-Id");
        var replay = string.Equals(HeaderString(resp, "Idempotency-Replayed"), "true", StringComparison.OrdinalIgnoreCase);
        return new ResponseMeta
        {
            RequestId = rid,
            CreditsCharged = HeaderInt(resp, "X-Credits-Charged"),
            CreditsRemaining = HeaderInt(resp, "X-Credits-Remaining"),
            RateLimit = HeaderInt(resp, "X-RateLimit-Limit"),
            RateRemaining = HeaderInt(resp, "X-RateLimit-Remaining"),
            IdempotentReplay = replay,
            HttpStatus = (int)resp.StatusCode,
        };
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private sealed class RequestOptions
    {
        public Dictionary<string, string?>? Query { get; set; }
        public object? Body { get; set; }
        public bool Idempotent { get; set; }
        public string? IdempotencyKey { get; set; }
        public string? BaseUrl { get; set; }
        public int? Retries { get; set; }
        public bool Envelope { get; set; } = true;
    }

    /// <summary>统一请求管线：信封解析、异常映射、退避重试。返回 data 的 JSON 元素（深拷贝，安全脱离响应）。</summary>
    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, RequestOptions opt)
    {
        var root = (opt.BaseUrl ?? BaseUrl).TrimEnd('/');
        var url = root + path;
        if (opt.Query != null && opt.Query.Count > 0)
        {
            var parts = opt.Query
                .Where(kv => kv.Value != null)
                .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}");
            var qs = string.Join("&", parts);
            if (qs.Length > 0) url += "?" + qs;
        }
        var attempts = opt.Retries ?? _maxRetries;
        var safe = method == HttpMethod.Get || opt.Idempotent;

        var extraIdemKey = (string?)null;
        if (opt.Idempotent)
        {
            extraIdemKey = !string.IsNullOrEmpty(opt.IdempotencyKey)
                ? opt.IdempotencyKey
                : Guid.NewGuid().ToString("N");
            if (extraIdemKey.Length is < 1 or > 128)
                throw new ValidationException("幂等键长度必须在 1~128 字符之间。");
        }

        async Task<JsonElement> DoOnceAsync()
        {
            HttpResponseMessage resp;
            using (var req = new HttpRequestMessage(method, url))
            {
                if (extraIdemKey != null) req.Headers.TryAddWithoutValidation("Idempotency-Key", extraIdemKey);
                if (opt.Body != null)
                {
                    var json = JsonSerializer.Serialize(opt.Body, JsonOpts);
                    req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }
                try
                {
                    resp = await _http.SendAsync(req).ConfigureAwait(false);
                }
                catch (OperationCanceledException e) when (!e.CancellationToken.IsCancellationRequested)
                {
                    throw new NetworkException($"网络请求超时: {e.Message}");
                }
                catch (HttpRequestException e)
                {
                    throw new NetworkException($"网络请求失败: {e.Message}");
                }
            }

            using (resp)
            {
                string text;
                try { text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); }
                catch (Exception e) { throw new NetworkException($"读取响应失败: {e.Message}"); }

                JsonElement payload;
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    payload = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    payload = JsonDocument.Parse(
                        $"{{\"code\":\"0001\",\"msg\":\"HTTP {(int)resp.StatusCode} 返回了非 JSON 内容\",\"data\":null}}"
                    ).RootElement.Clone();
                }

                // 裸响应端点（如 MCP health / callMcp）没有 code 信封
                if (!opt.Envelope)
                {
                    var metaBare = BuildMeta(resp, default);
                    LastMeta = metaBare;
                    if ((int)resp.StatusCode >= 400)
                    {
                        var snippet = text.Length > 200 ? text[..200] : text;
                        // 已拿到 HTTP 响应（服务端 4xx/5xx）归 ApiError；连接/超时失败在上面 catch 归 NetworkError。
                        throw new ApiException($"HTTP {(int)resp.StatusCode}: {snippet}",
                            meta: metaBare, statusCode: (int)resp.StatusCode);
                    }
                    return payload;
                }

                if (payload.ValueKind != JsonValueKind.Object)
                    payload = JsonDocument.Parse("{\"code\":\"0001\",\"msg\":\"响应格式异常\",\"data\":null}").RootElement.Clone();

                var meta = BuildMeta(resp, payload);
                LastMeta = meta;

                try
                {
                    Errors.RaiseForEnvelope(payload, (int)resp.StatusCode, meta);
                }
                catch (RateLimitException ex) when (ex.RetryAfter == null)
                {
                    var ra = HeaderString(resp, "Retry-After");
                    var parsed = Retry.ParseRetryAfter(ra);
                    if (parsed.HasValue)
                        throw new RateLimitException(ex.Message, ex.Code, ex.RequestId, ex.Suggestion,
                            ex.Retryable, ex.Meta, ex.StatusCode, parsed);
                    throw;
                }

                if (payload.TryGetProperty("data", out var data)) return data.Clone();
                return JsonDocument.Parse("null").RootElement.Clone();
            }
        }

        var attempt = 0;
        while (true)
        {
            try
            {
                return await DoOnceAsync().ConfigureAwait(false);
            }
            catch (SdkException ex)
            {
                if (attempt >= attempts || !ex.Retryable || !safe) throw;
                var wait = Retry.ResolveWait(ex, attempt, _jitter);
                await _sleep(wait).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = null, // 参数名已是契约 camelCase，原样输出
    };

    // ------------------------------------------------------------------ //
    // 本地参数校验（避免无谓扣点，见 SDK-DESIGN.md §5）
    // ------------------------------------------------------------------ //
    private static void CheckSize(int? size)
    {
        if (size.HasValue && (size.Value < 1 || size.Value > 100))
            throw new ValidationException($"size 必须在 1~100 之间（收到 {size.Value.ToString(CultureInfo.InvariantCulture)}）。");
    }

    private static void CheckSearchInput(string? keyword, string? owner)
    {
        if (string.IsNullOrEmpty(keyword) && string.IsNullOrEmpty(owner))
            throw new ValidationException("keyword 与 owner 至少提供一项。");
    }

    private static Dictionary<string, string?> Q(params (string k, string? v)[] items)
    {
        var d = new Dictionary<string, string?>();
        foreach (var (k, v) in items) if (v != null) d[k] = v;
        return d;
    }

    // ------------------------------------------------------------------ //
    // 9 个端点方法（与 operationId 对齐，参数以 openapi.yaml 为准）
    // ------------------------------------------------------------------ //

    /// <summary>商标检索与冲突判定（扣 10 点，自动注入幂等键）。</summary>
    public Task<JsonElement> SearchTrademarksAsync(
        string jurisdictionCode,
        string? keyword = null,
        string? owner = null,
        IEnumerable<string>? niceClasses = null,
        IEnumerable<string>? status = null,
        int current = 1,
        int size = 50,
        bool saveReport = false,
        string? reportTitle = null,
        string? intentMark = null,
        IEnumerable<string>? intentClasses = null,
        string? connectorCode = null,
        string? idempotencyKey = null)
    {
        CheckSize(size);
        CheckSearchInput(keyword, owner);
        var body = new Dictionary<string, object?>
        {
            ["jurisdictionCode"] = jurisdictionCode,
            ["current"] = current,
            ["size"] = size,
            ["saveReport"] = saveReport,
        };
        PutIf(body, "keyword", keyword);
        PutIf(body, "owner", owner);
        PutIf(body, "niceClasses", niceClasses?.ToArray());
        PutIf(body, "status", status?.ToArray());
        PutIf(body, "reportTitle", reportTitle);
        PutIf(body, "intentMark", intentMark);
        PutIf(body, "intentClasses", intentClasses?.ToArray());
        PutIf(body, "connectorCode", connectorCode);
        return RequestAsync(HttpMethod.Post, "/ip/trademark/search", new RequestOptions
        {
            Body = body, Idempotent = true, IdempotencyKey = idempotencyKey,
        });
    }

    /// <summary>外观设计检索（扣 10 点）。注意 CN 法域暂未开放。</summary>
    public Task<JsonElement> SearchDesignsAsync(
        string jurisdictionCode,
        string keyword,
        IEnumerable<string>? locarnoClasses = null,
        IEnumerable<string>? status = null,
        string? owner = null,
        bool saveReport = false,
        string? reportTitle = null,
        string? idempotencyKey = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["jurisdictionCode"] = jurisdictionCode,
            ["keyword"] = keyword,
            ["saveReport"] = saveReport,
        };
        PutIf(body, "locarnoClasses", locarnoClasses?.ToArray());
        PutIf(body, "status", status?.ToArray());
        PutIf(body, "owner", owner);
        PutIf(body, "reportTitle", reportTitle);
        return RequestAsync(HttpMethod.Post, "/ip/design/search", new RequestOptions
        {
            Body = body, Idempotent = true, IdempotencyKey = idempotencyKey,
        });
    }

    /// <summary>分页查询商标档案。</summary>
    public Task<JsonElement> ListTrademarksAsync(
        int current = 1,
        int size = 10,
        string? keyword = null,
        string? markText = null,
        string? ownerName = null,
        string? status = null,
        string? niceClass = null,
        string? markType = null,
        string? riskLevel = null,
        int? jurisdictionId = null,
        bool? isOwned = null,
        bool? isWatched = null,
        string? sortBy = null)
    {
        CheckSize(size);
        var query = Q(
            ("current", current.ToString(CultureInfo.InvariantCulture)),
            ("size", size.ToString(CultureInfo.InvariantCulture)),
            ("keyword", keyword), ("markText", markText), ("ownerName", ownerName),
            ("status", status), ("niceClass", niceClass), ("markType", markType),
            ("riskLevel", riskLevel), ("sortBy", sortBy),
            ("jurisdictionId", jurisdictionId?.ToString(CultureInfo.InvariantCulture)),
            ("isOwned", isOwned?.ToString().ToLowerInvariant()),
            ("isWatched", isWatched?.ToString().ToLowerInvariant()));
        return RequestAsync(HttpMethod.Get, "/ip/trademark/list", new RequestOptions { Query = query });
    }

    /// <summary>自动翻页迭代商标档案，逐个 yield 单条记录。</summary>
    public async IAsyncEnumerable<JsonElement> IterateTrademarksAsync(
        int size = 50,
        int? maxPages = null,
        string? keyword = null,
        string? markText = null,
        string? ownerName = null,
        string? status = null,
        string? niceClass = null,
        string? markType = null,
        string? riskLevel = null,
        int? jurisdictionId = null,
        bool? isOwned = null,
        bool? isWatched = null,
        string? sortBy = null)
    {
        CheckSize(size);
        var page = 1;
        var pages = 0;
        while (true)
        {
            if (maxPages.HasValue && pages >= maxPages.Value) yield break;
            var result = await ListTrademarksAsync(
                current: page, size: size, keyword: keyword, markText: markText, ownerName: ownerName,
                status: status, niceClass: niceClass, markType: markType, riskLevel: riskLevel,
                jurisdictionId: jurisdictionId, isOwned: isOwned, isWatched: isWatched, sortBy: sortBy
            ).ConfigureAwait(false);
            var records = ReadArray(result, "records");
            foreach (var rec in records) yield return rec.Clone();
            pages++;
            var total = ReadInt(result, "total") ?? 0;
            var totalPages = (total + size - 1) / size;
            if (records.Count == 0 || page >= totalPages) yield break;
            page++;
        }
    }

    /// <summary>分页查询排查报告。</summary>
    public Task<JsonElement> ListReportsAsync(int current = 1, int size = 10)
    {
        CheckSize(size);
        return RequestAsync(HttpMethod.Get, "/ip/report/list", new RequestOptions
        {
            Query = Q(("current", current.ToString(CultureInfo.InvariantCulture)),
                      ("size", size.ToString(CultureInfo.InvariantCulture))),
        });
    }

    /// <summary>工作台汇总统计。</summary>
    public Task<JsonElement> GetWorkbenchStatsAsync() =>
        RequestAsync(HttpMethod.Get, "/ip/workbench/stats", new RequestOptions());

    /// <summary>点数余额与用量查询（实时）。</summary>
    public Task<JsonElement> GetUsageAsync() =>
        RequestAsync(HttpMethod.Get, "/ip/usage", new RequestOptions());

    /// <summary>按 requestId 回查请求日志。查不到返回 null。</summary>
    public Task<JsonElement> QueryRequestLogAsync(string requestId)
    {
        if (string.IsNullOrEmpty(requestId) || requestId.Length > 64)
            throw new ValidationException("requestId 必须为 1~64 字符。");
        return RequestAsync(HttpMethod.Get, "/ip/requests", new RequestOptions
        {
            Query = Q(("requestId", requestId)),
        });
    }

    // ---- 数据能力：图形检索 / 商标公告 / 评审文书 / 海关备案（GET，读类 1 点）----
    // 返回 data 原始 JSON（结构随 mode 变化），由调用方按传入 mode 解析。

    /// <summary>图形检索：维也纳 VCL10 / 关键词换码 / 分类树 / 以图搜图。</summary>
    public Task<JsonElement> QueryViennaAsync(IDictionary<string, string?>? parameters = null) =>
        RequestAsync(HttpMethod.Get, "/ip/vienna/query", new RequestOptions
        {
            Query = parameters is null ? null : new Dictionary<string, string?>(parameters),
        });

    /// <summary>商标公告：CN 公告明细与期号 / 全球 7 局事件。</summary>
    public Task<JsonElement> QueryGazetteAsync(IDictionary<string, string?>? parameters = null) =>
        RequestAsync(HttpMethod.Get, "/ip/gazette/query", new RequestOptions
        {
            Query = parameters is null ? null : new Dictionary<string, string?>(parameters),
        });

    /// <summary>评审文书：CNIPA 298 万裁定书。</summary>
    public Task<JsonElement> QueryReviewAsync(IDictionary<string, string?>? parameters = null) =>
        RequestAsync(HttpMethod.Get, "/ip/review/query", new RequestOptions
        {
            Query = parameters is null ? null : new Dictionary<string, string?>(parameters),
        });

    /// <summary>海关备案：12 万条备案记录（可选接入）。</summary>
    public Task<JsonElement> QueryIprAsync(IDictionary<string, string?>? parameters = null) =>
        RequestAsync(HttpMethod.Get, "/ip/ipr/query", new RequestOptions
        {
            Query = parameters is null ? null : new Dictionary<string, string?>(parameters),
        });

    /// <summary>
    /// MCP 服务健康检查（无需鉴权，返回裸对象）。
    /// /mcp/health 在契约中未覆盖 servers，继承全局 /api/v1/open；只有 /mcp 主端点挂 /api/v1。
    /// 因此这里走默认 BaseUrl，不传 McpBaseUrl。
    /// </summary>
    public Task<JsonElement> GetMcpHealthAsync() =>
        RequestAsync(HttpMethod.Get, "/mcp/health", new RequestOptions { Envelope = false, Retries = 0 });

    /// <summary>MCP JSON-RPC 调用（scope: mcp）。默认不自动重试。</summary>
    public Task<JsonElement> CallMcpAsync(string method, object? parameters = null, int id = 1)
    {
        var body = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["id"] = id,
        };
        if (parameters != null) body["params"] = parameters;
        return RequestAsync(HttpMethod.Post, "/mcp", new RequestOptions
        {
            Body = body, BaseUrl = McpBaseUrl, Envelope = false, Retries = 0,
        });
    }

    // ------------------------------------------------------------------ //
    // 辅助
    // ------------------------------------------------------------------ //
    private static void PutIf(Dictionary<string, object?> body, string key, object? value)
    {
        if (value != null) body[key] = value;
    }

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static List<JsonElement> ReadArray(JsonElement obj, string name)
    {
        var list = new List<JsonElement>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            list.AddRange(v.EnumerateArray());
        return list;
    }
}
