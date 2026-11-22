using System.Globalization;
using System.Text.Json;

namespace Isud.Tm;

/// <summary>
/// 每次调用都解析的响应元数据（扣点/追踪/限流），成功失败都有。
/// 对应 SDK-DESIGN.md §5 的 ResponseMeta。
/// </summary>
public sealed class ResponseMeta
{
    public string? RequestId { get; init; }
    public int? CreditsCharged { get; init; }
    public int? CreditsRemaining { get; init; }
    public int? RateLimit { get; init; }
    public int? RateRemaining { get; init; }
    public bool IdempotentReplay { get; init; }
    public int? HttpStatus { get; init; }

    public override string ToString() =>
        $"request_id={RequestId} credits_charged={CreditsCharged?.ToString(CultureInfo.InvariantCulture)} " +
        $"credits_remaining={CreditsRemaining?.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>所有 SDK 异常的基类，携带语义化字段，绝不裸抛底层异常给调用方。</summary>
public abstract class SdkException : Exception
{
    /// <summary>信封业务错误码（如 8889）。</summary>
    public string Code { get; }
    /// <summary>请求追踪 ID，报障时提供给服务端。</summary>
    public string? RequestId { get; }
    /// <summary>服务端给出的下一步建议。</summary>
    public string? Suggestion { get; }
    /// <summary>是否可原样重试（信封 retryable 字段优先于类型默认值）。</summary>
    public bool Retryable { get; }
    /// <summary>HTTP 状态码。</summary>
    public int? StatusCode { get; }
    /// <summary>响应元数据（扣点/追踪）。</summary>
    public ResponseMeta Meta { get; }

    /// <summary>该异常类型默认是否可重试（子类覆盖）。</summary>
    protected virtual bool DefaultRetryable => false;

    protected SdkException(
        string message,
        string? code = null,
        string? requestId = null,
        string? suggestion = null,
        bool? retryable = null,
        ResponseMeta? meta = null,
        int? statusCode = null) : base(message)
    {
        Code = code ?? string.Empty;
        RequestId = requestId;
        Suggestion = suggestion;
        Retryable = retryable ?? DefaultRetryable;
        Meta = meta ?? new ResponseMeta();
        StatusCode = statusCode;
    }

    /// <summary>渲染到 Message 的可读文案（含错误码/建议/追踪 ID）。</summary>
    protected string Render()
    {
        var parts = new List<string> { Message };
        if (!string.IsNullOrEmpty(Code)) parts.Add($"[code={Code}]");
        if (!string.IsNullOrEmpty(Suggestion)) parts.Add($"建议: {Suggestion}");
        if (!string.IsNullOrEmpty(RequestId)) parts.Add($"(requestId={RequestId})");
        return string.Join(" ", parts);
    }

    /// <summary>给示例/终端用的完整友好提示（不裸 stack trace）。</summary>
    public string Friendly()
    {
        var lines = new List<string> { $"✗ {Message}" };
        if (!string.IsNullOrEmpty(Code)) lines.Add($"  错误码: {Code}");
        if (!string.IsNullOrEmpty(Suggestion)) lines.Add($"  建议: {Suggestion}");
        if (!string.IsNullOrEmpty(RequestId)) lines.Add($"  追踪ID: {RequestId}（报障时提供）");
        if (Meta.CreditsCharged.HasValue) lines.Add($"  本次扣点: {Meta.CreditsCharged.Value.ToString(CultureInfo.InvariantCulture)}");
        return string.Join("\n", lines);
    }
}

/// <summary>8889 / HTTP 401：密钥缺失、无效、禁用、过期或 scope 不足。不可重试。</summary>
public sealed class AuthenticationException : SdkException
{
    protected override bool DefaultRetryable => false;
    public AuthenticationException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null, int? statusCode = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode) { }
}

/// <summary>9002 限流 / 9003 每日额度：HTTP 429，携带 retry_after 秒数。</summary>
public sealed class RateLimitException : SdkException
{
    protected override bool DefaultRetryable => true;
    /// <summary>服务端给出的重试等待秒数（信封 retryAfter / Retry-After 头）。</summary>
    public int? RetryAfter { get; }
    public RateLimitException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null,
        int? statusCode = null, int? retryAfter = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode)
    {
        RetryAfter = retryAfter;
    }
}

/// <summary>9001 参数错误（含幂等键误用）。不可重试，带 suggestion。</summary>
public sealed class ValidationException : SdkException
{
    protected override bool DefaultRetryable => false;
    public ValidationException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null, int? statusCode = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode) { }
}

/// <summary>0002：数据源未接入/类型未开放。不可重试，不扣点。</summary>
public sealed class CapabilityException : SdkException
{
    protected override bool DefaultRetryable => false;
    public CapabilityException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null, int? statusCode = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode) { }
}

/// <summary>0001 通用业务错误。retryable 由信封字段决定。</summary>
public sealed class ApiException : SdkException
{
    public ApiException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null, int? statusCode = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode) { }
}

/// <summary>连接失败、超时、5xx。可重试。</summary>
public sealed class NetworkException : SdkException
{
    protected override bool DefaultRetryable => true;
    public NetworkException(string message, string? code = null, string? requestId = null,
        string? suggestion = null, bool? retryable = null, ResponseMeta? meta = null, int? statusCode = null)
        : base(message, code, requestId, suggestion, retryable, meta, statusCode) { }
}

/// <summary>信封错误码 → 异常类型映射的静态入口（对应 SDK-DESIGN.md §3）。</summary>
public static class Errors
{
    private static bool? ReadBool(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
            return n;
        return null;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// 根据信封 + HTTP 状态码抛出对应异常。成功（0000）时静默返回。
    /// 优先级：先看 HTTP 状态码（401/429），再看信封 code。
    /// </summary>
    public static void RaiseForEnvelope(JsonElement envelope, int httpStatus, ResponseMeta meta)
    {
        var code = ReadString(envelope, "code") ?? string.Empty;
        var msg = ReadString(envelope, "msg") ?? "请求失败";
        var requestId = ReadString(envelope, "requestId") ?? meta.RequestId;
        var suggestion = ReadString(envelope, "suggestion");
        var retryable = ReadBool(envelope, "retryable");
        var retryAfter = ReadInt(envelope, "retryAfter");

        if (code == "0000") return;

        if (httpStatus == 401 || code == "8889")
            throw new AuthenticationException(msg, code, requestId, suggestion, retryable, meta, httpStatus);

        if (httpStatus == 429 || code == "9002" || code == "9003")
            throw new RateLimitException(msg, code, requestId, suggestion, retryable, meta, httpStatus, retryAfter);

        SdkException ex = code switch
        {
            "9001" => new ValidationException(msg, code, requestId, suggestion, retryable, meta, httpStatus),
            "0002" => new CapabilityException(msg, code, requestId, suggestion, retryable, meta, httpStatus),
            _ => new ApiException(msg, code, requestId, suggestion, retryable, meta, httpStatus),
        };
        throw ex;
    }
}
