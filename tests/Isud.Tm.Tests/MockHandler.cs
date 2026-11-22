using System.Net;
using System.Text;

namespace Isud.Tm.Tests;

/// <summary>记录一次调用（方法、URL、头、体），便于断言。</summary>
public sealed record Call(string Method, string Url, Dictionary<string, string> Headers, string? Body);

/// <summary>
/// 测试用 HttpMessageHandler：记录请求并把响应交给注入的 handler 工厂。
/// 等价于 Python 的 httpx.MockTransport。
/// </summary>
public sealed class MockHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;
    public List<Call> Calls { get; } = new();

    public MockHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        _respond = respond;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
            headers[h.Key] = string.Join(",", h.Value);
        Calls.Add(new Call(request.Method.Method, request.RequestUri!.ToString(), headers, body));
        return _respond(request, Calls.Count);
    }
}

/// <summary>测试响应构造工具。</summary>
public static class Resp
{
    public static HttpResponseMessage Json(string json, int status = 200, (string, string)[]? headers = null)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (headers != null)
            foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v);
        return r;
    }

    /// <summary>构造信封响应 JSON。dataJson 为原始 JSON 片段（如 {"conclusion":"安全"}）。</summary>
    public static string Envelope(string dataJson = "null", string code = "0000", string msg = "成功",
        string? requestId = null, string? suggestion = null, bool? retryable = null, int? retryAfter = null)
    {
        var parts = new List<string>
        {
            $"\"code\":\"{code}\"",
            $"\"msg\":\"{msg}\"",
            $"\"data\":{dataJson}",
        };
        if (requestId != null) parts.Add($"\"requestId\":\"{requestId}\"");
        if (suggestion != null) parts.Add($"\"suggestion\":\"{suggestion}\"");
        if (retryable.HasValue) parts.Add($"\"retryable\":{retryable.Value.ToString().ToLowerInvariant()}");
        if (retryAfter.HasValue) parts.Add($"\"retryAfter\":{retryAfter.Value}");
        return "{" + string.Join(",", parts) + "}";
    }
}

/// <summary>极简测试 runner：收集并执行测试，零第三方依赖。</summary>
public sealed class TestRunner
{
    private readonly List<(string Name, Func<Task> Body)> _tests = new();
    public void Add(string name, Func<Task> body) => _tests.Add((name, body));
    public void Add(string name, Action body) => _tests.Add((name, () => { body(); return Task.CompletedTask; }));

    public async Task<int> RunAsync()
    {
        var passed = 0;
        var failed = 0;
        foreach (var (name, body) in _tests)
        {
            try
            {
                await body();
                Console.WriteLine($"  PASS  {name}");
                passed++;
            }
            catch (Exception e)
            {
                Console.WriteLine($"  FAIL  {name}");
                Console.WriteLine($"        {e.GetType().Name}: {e.Message}");
                failed++;
            }
        }
        Console.WriteLine();
        Console.WriteLine($"结果: {passed} 通过 / {failed} 失败 / 共 {_tests.Count}");
        return failed == 0 ? 0 : 1;
    }
}

public static class Check
{
    public static void True(bool cond, string msg) { if (!cond) throw new Exception("断言失败: " + msg); }
    public static void Equal<T>(T expected, T actual, string msg)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"断言失败: {msg}（期望 {expected}，实际 {actual}）");
    }
    public static void Contains(string needle, string haystack, string msg)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new Exception($"断言失败: {msg}（未在内容中找到 {needle}）: {haystack}");
    }
}
