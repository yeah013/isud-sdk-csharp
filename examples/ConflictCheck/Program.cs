using System.Text.Json;
using Isud.Tm;

// 示例1：近似商标排查
// 用法：设置 ISUD_API_KEY 后 dotnet run --project examples/ConflictCheck
var key = Environment.GetEnvironmentVariable("ISUD_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.WriteLine("请先设置环境变量 ISUD_API_KEY（在 https://app.isud.cn/ 控制台创建）。");
    return 1;
}

var word = args.Length > 0 ? args[0] : "优标宝";
var jurisdiction = args.Length > 1 ? args[1] : "CN";

try
{
    using var client = new Client(key);
    var result = await client.SearchTrademarksAsync(jurisdiction, keyword: word, size: 10);

    Console.WriteLine($"=== 近似商标排查：{word} / {jurisdiction} ===");
    Console.WriteLine($"结论: {Get(result, "conclusion") ?? "(无)"}");
    Console.WriteLine($"命中总数: {Get(result, "total") ?? "0"}");
    if (result.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
    {
        foreach (var r in records.EnumerateArray().Take(5))
            Console.WriteLine($"  - {Get(r, "markText") ?? "?"} / {Get(r, "status") ?? "?"}");
    }
    Console.WriteLine($"本次扣点: {client.LastMeta.CreditsCharged?.ToString() ?? "?"}");
    Console.WriteLine($"剩余点数: {client.LastMeta.CreditsRemaining?.ToString() ?? "?"}");
    Console.WriteLine($"追踪ID: {client.LastMeta.RequestId ?? "(无)"}");
    return 0;
}
catch (SdkException ex)
{
    // 友好提示，不裸 stack trace
    Console.WriteLine(ex.Friendly());
    return 2;
}

static string? Get(JsonElement obj, string name) =>
    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
        ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()
        : null;
