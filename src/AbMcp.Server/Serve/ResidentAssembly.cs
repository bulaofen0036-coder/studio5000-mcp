using System.Diagnostics;
using System.Text.Json.Nodes;
using AbMcp.Server.Tools;
using ModelContextProtocol.Protocol;

namespace AbMcp.Server.Serve;

internal static class ResidentAssembly
{
    public static async Task<CallToolResult> AssembleProgram(Session session, string manifest, bool proxy = true,
        bool sentinel = false, int timeoutSec = 3600)
    {
        if (timeoutSec is < 1 or > 3600) throw new UserError("timeoutSec 必须在 1 到 3600 之间。");
        manifest = Path.GetFullPath(manifest);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        var clock = Stopwatch.StartNew();
        var paths = new List<string> { manifest };
        var proxyManifest = Path.Combine(Path.GetDirectoryName(manifest)!, "manifest.proxy.json");
        if (proxy && File.Exists(proxyManifest) && !manifest.EndsWith("proxy.json", StringComparison.OrdinalIgnoreCase))
            paths.Add(proxyManifest);

        var inputs = paths.Select(path => (Path: path, Data: JsonNode.Parse(File.ReadAllText(path))
            ?? throw new UserError("装配清单为空。"))).ToArray();
        foreach (var item in inputs)
        {
            session.ValidateOutputPath!(Path.GetFullPath((string?)item.Data["acd"] ?? throw new UserError("装配清单缺少 acd。")));
            session.ValidateOutputPath(Path.ChangeExtension(item.Path, ".report.json"));
        }
        var results = new List<object>();
        JsonNode? lastReport = null;
        foreach (var item in inputs)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var report = await Assemble.RunManifestAsync(item.Data, item.Path, Path.ChangeExtension(item.Path, ".report.json"),
                session, TextWriter.Null, timeout.Token);
            results.Add(AssembleTools.SummarizeAssembly(item.Path, report));
            EnsureReadyForNext(report);
            lastReport = report;
        }

        object? sentinelResult = sentinel ? Assemble.CurrentHandleSentinelResult(lastReport, Path.ChangeExtension(inputs[^1].Path, ".report.json")) : null;
        if (sentinel && sentinelResult is null)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var data = inputs[^1].Data.DeepClone();
            string name = (string?)data["name"] ?? throw new UserError("装配清单缺少 name。");
            string aoi = "SrvSentinel_" + Guid.NewGuid().ToString("N")[..10];
            string fragment = session.NewWorkFile("sentinel");
            Assemble.WriteSentinel(fragment, name, aoi, (int?)data["revision"] ?? 37, "Sentinel_Undefined_Tag_X9");
            data["acd"] = session.NewWorkFile("sentinel", ".ACD");
            data["overwrite"] = false;
            data["build"] = true;
            data["reopen"] = true;
            data["fastVerify"] = false;
            data["locate"] = false;
            data["steps"]!.AsArray().Add(new JsonObject { ["file"] = fragment, ["collision"] = "overwrite" });
            var reportPath = session.NewWorkFile("sentinel_report", ".json");
            var report = await Assemble.RunManifestAsync(data, inputs[^1].Path, reportPath, session, TextWriter.Null, timeout.Token);
            EnsureReadyForNext(report);
            var verify = report["verify"]?["result"];
            string? code = (string?)verify?["code"];
            bool realBuild = report["importFailed"]?.GetValue<int>() == 0 && verify?["built"]?.GetValue<bool>() == false
                && code is "RxSTX_E_TAG_NOT_FOUND" or "RxCMP_E_OPERAND_TAGNOTFOUND";
            sentinelResult = new { realBuild, code, report = reportPath };
        }
        return Tool.Text(J.S(new { ok = true, tool = "AssembleProgram", ms = clock.ElapsedMilliseconds,
            result = new { results, sentinel = sentinelResult } }), false);
    }

    static void EnsureReadyForNext(JsonNode report)
    {
        if (report["closeError"] is { } error) throw new UserError($"装配工程关闭失败：{error}");
        if (report["exception"] is { } exception) throw new UserError($"装配失败：{exception}");
    }

}
