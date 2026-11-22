using System.Globalization;

namespace Isud.Tm;

/// <summary>
/// Retry-After 退避策略 —— 与 Python/TS 行为对齐，见 SDK-DESIGN.md §4。
/// </summary>
public static class Retry
{
    /// <summary>单次等待上限：即便服务端 Retry-After 很长，也不长时间阻塞用户。</summary>
    public const int MaxWaitSeconds = 60;
    /// <summary>指数退避基数与上限。</summary>
    public const double BaseBackoff = 1.0;
    public const double MaxBackoff = 30.0;

    /// <summary>解析 Retry-After 头：整数秒 或 HTTP-date。无法解析返回 null。</summary>
    public static int? ParseRetryAfter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return Math.Max(0, seconds);
        if (!string.IsNullOrEmpty(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
        {
            var delta = dt - DateTimeOffset.UtcNow;
            return Math.Max(0, (int)delta.TotalSeconds);
        }
        return null;
    }

    /// <summary>第 attempt 次（从 0 起）指数退避秒数，可选抖动防惊群。</summary>
    public static double ExponentialBackoff(int attempt, bool jitter = true)
    {
        var raw = Math.Min(BaseBackoff * Math.Pow(2, attempt), MaxBackoff);
        if (jitter)
        {
            // 0.5 + rand*0.5，避免惊群；测试时可用 jitter:false 得确定性值
            raw *= 0.5 + Random.Shared.NextDouble() * 0.5;
        }
        return raw;
    }

    /// <summary>
    /// 决定本次重试等待秒数，上限 60s。
    /// 优先级：RateLimitException.RetryAfter > 指数退避（Network 与其它）。
    /// </summary>
    public static double ResolveWait(SdkException exc, int attempt, bool jitter = true)
    {
        double wait;
        if (exc is RateLimitException rate && rate.RetryAfter.HasValue)
            wait = rate.RetryAfter.Value;
        else
            wait = ExponentialBackoff(attempt, jitter);
        return Math.Max(0.0, Math.Min(wait, MaxWaitSeconds));
    }
}
