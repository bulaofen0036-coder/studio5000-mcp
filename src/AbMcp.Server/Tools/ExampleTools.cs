using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

/// <summary>案例库：每个案例都是真编译通过、带验收场景的完整写法，可照抄或按 calls.json 重放。</summary>
[McpServerToolType]
public static class ExampleTools
{
    internal static string? FindExamples()
    {
        var env = Environment.GetEnvironmentVariable("ABMCP_EXAMPLES");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return Path.GetFullPath(env);
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "examples");
            if (Directory.Exists(c) && Directory.EnumerateDirectories(c).Any(x => File.Exists(Path.Combine(x, "case.md")))) return c;
        }
        return null;
    }

    static string Title(string caseMd)
    {
        foreach (var line in File.ReadLines(caseMd))
            if (line.TrimStart().StartsWith('#')) return line.TrimStart('#', ' ');
        return Path.GetFileName(Path.GetDirectoryName(caseMd)!);
    }

    [McpServerTool(Name = "ListExamples", ReadOnly = true), Description("列出案例库：电机启停、正反转、星三角、模拟量报警、PID、阀门 AOI、电机数组、顺序控制、产量统计、天车行走、MSG、报警、时钟定时、FIFO 等典型工程写法。每个都真编译通过。filter 按名称或标题子串过滤。接着用 GetExample(name) 取全文。")]
    public static string ListExamples([Description("名称或标题子串，可空")] string? filter = null)
    {
        var root = FindExamples();
        if (root is null) return J.S(new { ok = false, error = "找不到案例库目录 examples（或设环境变量 ABMCP_EXAMPLES）。" });
        var items = Directory.EnumerateDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Where(d => File.Exists(Path.Combine(d, "case.md")))
            .Select(d => new
            {
                name = Path.GetFileName(d), title = Title(Path.Combine(d, "case.md")),
                hasCalls = File.Exists(Path.Combine(d, "calls.json")),
            })
            .Where(x => string.IsNullOrWhiteSpace(filter) || x.name.Contains(filter, StringComparison.OrdinalIgnoreCase) || x.title.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return J.S(new { ok = true, root, count = items.Count, examples = items });
    }

    [McpServerTool(Name = "GetExample", ReadOnly = true), Description("取一个案例的全文：case.md（需求、标签表、写法要点、易错点）、calls.json（建出它的 MCP 调用序列，可照着重放）和导出的 L5X 文件绝对路径（program.L5X 是程序导出，aoi_*/udt_* 是单个定义，都可用 ImportL5X 导入）。")]
    public static string GetExample([Description("案例名，如 C04_AnalogAlarm（ListExamples 里的 name）")] string name,
        [Description("true 时附带 calls.json 全文（可能较长）")] bool includeCalls = true)
    {
        if (string.IsNullOrWhiteSpace(name)) return J.S(new { ok = false, error = "name 必填：先用 ListExamples 看名字。" });
        var root = FindExamples();
        if (root is null) return J.S(new { ok = false, error = "找不到案例库目录 examples。" });
        var all = Directory.EnumerateDirectories(root).Where(d => File.Exists(Path.Combine(d, "case.md"))).ToList();
        var dir = all.FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
        if (dir is null)
        {
            var hits = all.Where(d => Path.GetFileName(d).Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count > 1) return J.S(new { ok = false, error = $"\"{name}\" 匹配到多个案例，请写全名。", candidates = hits.Select(Path.GetFileName) });
            dir = hits.FirstOrDefault();
        }
        if (dir is null) return J.S(new { ok = false, error = "没有案例 " + name + "，先用 ListExamples 看名字。" });
        string? Read(string f) => File.Exists(Path.Combine(dir, f)) ? File.ReadAllText(Path.Combine(dir, f)) : null;
        var problems = new List<string>();
        JsonNode? Json(string f)
        {
            var t = Read(f);
            if (t is null) return null;
            try { return JsonNode.Parse(t); } catch (System.Text.Json.JsonException e) { problems.Add($"{f} 不是合法 JSON：{e.Message}"); return null; }
        }
        var calls = includeCalls ? Json("calls.json") : null;
        return J.S(new
        {
            ok = problems.Count == 0, name = Path.GetFileName(dir), dir,
            problems = problems.Count > 0 ? problems : null,
            caseMd = Read("case.md"),
            calls,
            l5x = Directory.EnumerateFiles(dir, "*.L5X").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        });
    }
}
