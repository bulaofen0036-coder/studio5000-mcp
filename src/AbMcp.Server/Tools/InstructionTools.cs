using System.ComponentModel;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class InstructionTools
{
    [McpServerTool(Name = "GetInstructionInfo", ReadOnly = true), Description("读取 V37 指令目录：操作数、结构类型、语言支持、真编译结果、所需标签和已验证样例。仅离线读取目录，不打开工程。pass 只证明所列样例真编译通过，不证明全部类型组合和运行行为。")]
    public static CallToolResult GetInstructionInfo([Description("指令助记符，如 TON、PIDE、COP")] string mnemonic,
        [Description("true 时附带目录来源、验证证据文件和操作数推断来源（排查目录本身用）")] bool verbose = false)
    {
        try
        {
            var entry = InstructionData.Get(mnemonic);
            if (entry is null) return Tool.Text(J.S(new { ok = false, error = "目录中没有指令 " + mnemonic }), true);
            return verbose
                ? Tool.Text(J.S(new { ok = true, catalog = InstructionData.Source, result = entry }), false)
                : Tool.Text(J.S(new { ok = true, result = Compact(entry) }), false);
        }
        catch (Exception e) { return Tool.Text(J.S(new { ok = false, error = e.Message }), true); }
    }

    /// <summary>默认返回只留写代码要用的字段：去掉帮助文件路径、验证证据路径、推断来源和与通用操作数重复的分语言列表。</summary>
    static System.Text.Json.Nodes.JsonObject Compact(System.Text.Json.Nodes.JsonObject e)
    {
        e.Remove("source");
        void Trim(System.Text.Json.Nodes.JsonNode? list)
        {
            if (list is not System.Text.Json.Nodes.JsonArray a) return;
            foreach (var o in a.OfType<System.Text.Json.Nodes.JsonObject>()) { o.Remove("rawTypes"); o.Remove("dirSource"); }
        }
        Trim(e["operands"]);
        if (e["operandsByLanguage"] is System.Text.Json.Nodes.JsonObject byLang)
        {
            var common = e["operands"]?.ToJsonString();
            foreach (var key in byLang.Select(kv => kv.Key).ToList())
            {
                Trim(byLang[key]);
                if (byLang[key] is not System.Text.Json.Nodes.JsonArray a || a.Count == 0 || a.ToJsonString() == common) byLang.Remove(key);
            }
            if (byLang.Count == 0) e.Remove("operandsByLanguage");
        }
        if (e["languages"] is System.Text.Json.Nodes.JsonObject langs)
            foreach (var (_, v) in langs)
            {
                if (v is not System.Text.Json.Nodes.JsonObject l) continue;
                l.Remove("attempts");
                if (l["sample"] is System.Text.Json.Nodes.JsonObject sm)
                    foreach (var k in new[] { "evidence", "runDirectory", "controller", "revision" }) sm.Remove(k);
            }
        return e;
    }

    public static object Coverage(string? filter = null, string? status = null, bool includeInstructions = true)
    {
        var all = InstructionData.All();
        var entries = all.Where(x => string.IsNullOrEmpty(filter) || x["mnemonic"]!.GetValue<string>().Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Where(x => string.IsNullOrEmpty(status) || new[] { "RLL", "ST" }.Any(l => string.Equals(x["languages"]?[l]?["status"]?.GetValue<string>(), status, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return new
        {
            source = InstructionData.Source,
            controller = "5069-L330ER", revision = 37,
            total = all.Count, count = entries.Count,
            byLanguage = new[] { "RLL", "ST" }.ToDictionary(l => l, l => all.GroupBy(x => x["languages"]![l]!["status"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.Count())),
            instructions = includeInstructions ? entries.Select(x => new {
                mnemonic = x["mnemonic"]!.GetValue<string>(), category = x["category"]!.GetValue<string>(),
                RLL = x["languages"]!["RLL"]!["status"]!.GetValue<string>(), ST = x["languages"]!["ST"]!["status"]!.GetValue<string>()
            }).ToList() : null,
            limitation = "pass 只验证目录中的具体样例及其标签；未验证全部操作数类型组合或控制器运行行为",
        };
    }
}
