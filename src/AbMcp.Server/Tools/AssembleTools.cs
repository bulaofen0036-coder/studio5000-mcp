using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

/// <summary>
/// 整批装配：按清单新建工程、逐片段导入、保存并真编译；以及 V37 指令真编译覆盖表。
/// 装配在子进程里跑，不碰常驻工程，也不占它的串行锁。
/// </summary>
[McpServerToolType]
public static class AssembleTools
{
    static async Task<CallToolResult> Free(string name, Func<Task<object?>> body)
    {
        var sw = Stopwatch.StartNew();
        try { var result = await body(); return Tool.Text(J.S(new { ok = true, tool = name, ms = sw.ElapsedMilliseconds, result }), false); }
        catch (Exception e) { return Tool.Text(J.S(new { ok = false, tool = name, ms = sw.ElapsedMilliseconds, error = e is UserError ? e.Message : $"{e.GetType().Name}: {e.Message}" }), true); }
    }

    static async Task<(int code, string stdout, string stderr)> Exec(string file, IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new UserError($"启动 {file} 失败");
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new UserError($"{Path.GetFileName(file)} 超过 {timeoutMs / 1000}s 没结束，已终止"); }
        return (p.ExitCode, await o, await e);
    }

    static JsonNode? ReadJson(string path) => File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;

    [McpServerTool(Name = "ListSupportedInstructions", ReadOnly = true), Description("""
        V37 指令真编译覆盖表：每条指令在 V37 真编译下的验证状态（pass/fail/needs-hw/not-applicable/pending）。
        filter 按指令名子串过滤，status 按状态过滤。
        """)]
    public static Task<CallToolResult> ListSupportedInstructions(
        [Description("可选：指令名子串")] string? filter = null, [Description("可选：pass/fail/needs-hw/not-applicable/pending")] string? status = null)
        => Free(nameof(ListSupportedInstructions), () => Task.FromResult<object?>(InstructionTools.Coverage(filter, status)));

    [McpServerTool(Name = "AssembleProgram"), Description("""
        按装配清单新建工程、逐片段导入、保存并编译。失败时可二分定位，常驻模式使用独立临时工程槽。
        默认关闭重开再编译。清单 fastVerify=true 可在 V37 5069-L330ER Physical Build 走当次必错哨兵、精确恢复、原工程真编译，证据不足自动重开。
        proxy=true 且同目录有 manifest.proxy.json 时一并跑代理工程（1769 系列真编译靠它）。sentinel=true 会返回真编译哨兵证据。
        """)]
    public static Task<CallToolResult> AssembleProgram([Description("manifest.json 路径")] string manifest, [Description("同时装配代理清单")] bool proxy = true,
        [Description("跑必错哨兵")] bool sentinel = false, [Description("超时秒")] int timeoutSec = 3600) => Free(nameof(AssembleProgram), async () =>
    {
        if (!File.Exists(manifest)) throw new UserError($"清单不存在：{manifest}");
        var self = Environment.ProcessPath ?? throw new UserError("取不到本程序路径");
        var list = new List<string> { manifest };
        var px = Path.Combine(Path.GetDirectoryName(manifest)!, "manifest.proxy.json");
        if (proxy && File.Exists(px) && !manifest.EndsWith("proxy.json", StringComparison.OrdinalIgnoreCase)) list.Add(px);
        var results = new List<object>();
        JsonNode? lastReport = null;
        foreach (var m in list)
        {
            var (_, so, se) = await Exec(self, ["assemble", m], timeoutSec * 1000);
            var rep = ReadJson(Path.ChangeExtension(m, ".report.json"));
            if (rep is null) throw new UserError($"装配没出报告：{(se + so)[^Math.Min(2000, (se + so).Length)..]}");
            results.Add(SummarizeAssembly(m, rep));
            lastReport = rep;
        }
        object? sent = sentinel
            ? Assemble.CurrentHandleSentinelResult(lastReport, Path.ChangeExtension(list[^1], ".report.json"))
              ?? new { realBuild = (bool?)null, message = "本次装配没有产生哨兵证据：需要清单 fastVerify=true，且目标为 V37 5069-L330ER" }
            : null;
        return new { results, sentinel = sent };
    });

    internal static object SummarizeAssembly(string manifest, JsonNode report)
    {
        var v = report["verify"]?["result"];
        return new
        {
            manifest, acd = (string?)report["acd"], importFailed = (int?)report["importFailed"],
            importErrors = report["steps"]!.AsArray().Where(s => s!["ok"]!.GetValue<bool>() == false).Take(20)
                .Select(s => new { file = Path.GetFileName((string)s!["file"]!), code = (string?)s["code"], log = s["importLog"]?.AsArray().Take(3).Select(l => l!.DeepClone()) }),
            built = v?["built"]?.GetValue<bool>(), code = (string?)v?["code"], error = (string?)v?["error"] ?? (string?)report["exception"],
            reopened = report["reopen"]?.GetValue<bool>(), fastVerify = report["fastVerify"]?.DeepClone(),
            located = v?["located"] is JsonNode lc ? new { note = (string?)lc["note"], status = (string?)lc["status"], candidates = lc["candidates"]?.DeepClone() } : null,
        };
    }
}
