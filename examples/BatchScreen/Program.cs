using System.Globalization;
using System.Text;
using System.Text.Json;
using Isud.Tm;

// 示例2：批量风险筛查（读商标名列表 → 逐个检索 → 汇总导出 CSV）
// 用法：dotnet run --project examples/BatchScreen -- words.txt [ jurisdiction ]
// words.txt 每行一个商标名；输出 screen_result.csv
var key = Environment.GetEnvironmentVariable("ISUD_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.WriteLine("请先设置环境变量 ISUD_API_KEY。");
    return 1;
}
if (args.Length < 1 || !File.Exists(args[0]))
{
    Console.WriteLine("用法: dotnet run --project examples/BatchScreen -- words.txt [jurisdiction]");
    return 1;
}

var jurisdiction = args.Length > 1 ? args[1] : "CN";
var words = File.ReadAllLines(args[0]).Where(w => !string.IsNullOrWhiteSpace(w)).ToArray();
var rows = new List<(string Word, string Risk, string Total, string RequestId)>();
int totalCharged = 0;

using var client = new Client(key);
foreach (var word in words)
{
    try
    {
        // 用业务单号做幂等键：重跑不重复扣点
        var idem = $"batch-{DateTime.UtcNow:yyyyMMdd}-{word}";
        var result = await client.SearchTrademarksAsync(jurisdiction, keyword: word, size: 5, idempotencyKey: idem);
        rows.Add((word, Get(result, "riskLevel") ?? Get(result, "conclusion") ?? "?",
                  Get(result, "total") ?? "0", client.LastMeta.RequestId ?? ""));
        totalCharged += client.LastMeta.CreditsCharged ?? 0;
        Console.WriteLine($"✓ {word}: {rows[^1].Risk}");
    }
    catch (SdkException ex)
    {
        rows.Add((word, "ERROR:" + ex.Code, "0", ex.RequestId ?? ""));
        Console.WriteLine($"✗ {word}: {ex.Message}");
    }
}

// 用量查询（示例幂等/扣点之外的余额回读）
try
{
    var usage = await client.GetUsageAsync();
    Console.WriteLine($"剩余点数: {Get(usage, "remaining") ?? Get(usage, "balance") ?? "?"}");
}
catch (SdkException ex) { Console.WriteLine("用量查询失败: " + ex.Message); }

var sb = new StringBuilder();
sb.AppendLine("word,risk,total,requestId");
foreach (var r in rows)
    sb.AppendLine(string.Join(",", r.Word, r.Risk, r.Total, r.RequestId).Replace("\n", " "));
File.WriteAllText("screen_result.csv", sb.ToString(), Encoding.UTF8);
Console.WriteLine($"已导出 {rows.Count} 行到 screen_result.csv，累计扣点 {totalCharged.ToString(CultureInfo.InvariantCulture)}");
return 0;

static string? Get(JsonElement obj, string name) =>
    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
        ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()
        : null;
