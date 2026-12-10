using System.Text.Json;
using AbMcp.Server.Tools;
using ModelContextProtocol.Protocol;

namespace AbMcp.Server.Serve;

/// <summary>常驻模式下由前端进程直接回答的只读工具：只读本地文件/目录数据，不需要 SDK 和工程会话。</summary>
internal static class LocalTools
{
    static string? Str(IDictionary<string, JsonElement>? a, string k) =>
        a is not null && a.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool Bool(IDictionary<string, JsonElement>? a, string k, bool dflt) =>
        a is not null && a.TryGetValue(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : dflt;

    public static CallToolResult? TryCall(string name, IDictionary<string, JsonElement>? a)
    {
        try
        {
            return name switch
            {
                "GetAuthoringGuide" => Tool.Text(GuideTools.GetAuthoringGuide(Str(a, "topic")), false),
                "GetInstructionInfo" => InstructionTools.GetInstructionInfo(Str(a, "mnemonic") ?? "", Bool(a, "verbose", false)),
                "ListExamples" => Tool.Text(ExampleTools.ListExamples(Str(a, "filter")), false),
                "GetExample" => Tool.Text(ExampleTools.GetExample(Str(a, "name") ?? "", Bool(a, "includeCalls", true)), false),
                _ => null,
            };
        }
        catch (Exception e) { return Tool.Text(J.S(new { ok = false, tool = name, error = e.Message }), true); }
    }
}
