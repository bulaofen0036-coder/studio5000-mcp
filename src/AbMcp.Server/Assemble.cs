// abmcp assemble <manifest.json> [report.json]   新建工程 → 按顺序局部导入片段 → 保存 → 真编译（失败则二分定位）→ 报告
// abmcp proc [过滤子串]                           列出 V37 支持的控制器型号
// 用途：外部工具生成的大量片段逐个导入，导入期错误带行列号（ImportLog），整工程打开只给一句「导入中止」。
// manifest：
// { "acd": "E:\\x\\out.ACD", "processor": "5069-L330ER", "name": "Crane5T", "revision": 37, "overwrite": true,
//   "steps": [ { "file": "E:\\x\\01_types.L5X" }, { "file": "...", "xpath": "Controller/Programs", "collision": "overwrite" } ],
//   "stopOnError": false, "build": true, "locate": true, "maxBuilds": 40, "fastVerify": false }
// steps[].file 也可以是目录：按文件名排序导入其中全部 .L5X。
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AbMcp.Server.Tools;
using ModelContextProtocol.Protocol;
using RockwellAutomation.LogixDesigner;

namespace AbMcp.Server;

public static class Assemble
{
    public static async Task<int> ProcAsync(string[] args)
    {
        var d = await LogixProject.GetProcessorTypesAsync(37);
        var all = new List<string>();
        foreach (var kv in d) all.Add(kv.Key);
        var names = all.Where(k => args.Length == 0 || k.Contains(args[0], StringComparison.OrdinalIgnoreCase)).OrderBy(k => k).ToList();
        foreach (var n in names) Console.WriteLine(n);
        return 0;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("用法：abmcp assemble <manifest.json> [report.json]"); return 2; }
        var man = JsonNode.Parse(File.ReadAllText(args[0]))!;
        var reportPath = args.Length > 1 ? args[1] : Path.ChangeExtension(args[0], ".report.json");
        await using var s = new Session();
        var report = await RunManifestAsync(man, args[0], reportPath, s, Console.Out);
        return report["exception"] is null && (report["importFailed"]?.GetValue<int>() ?? 0) == 0 ? 0 : 1;
    }

    internal static async Task<JsonObject> RunManifestAsync(JsonNode man, string manifestPath, string reportPath,
        Session s, TextWriter output, CancellationToken cancellation = default)
    {
        var acd = (string)man["acd"]!;
        var report = new JsonObject { ["manifest"] = Path.GetFullPath(manifestPath), ["acd"] = acd, ["started"] = DateTime.Now.ToString("s") };
        var steps = new JsonArray(); report["steps"] = steps;
        var sw = Stopwatch.StartNew();
        int failed = 0;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var processor = (string)man["processor"]!;
            var name = (string)man["name"]!;
            var revision = man["revision"]?.GetValue<int>() ?? 37;
            var target = (string?)man["target"] ?? "Physical";
            var shouldBuild = man["build"]?.GetValue<bool>() != false;
            var wantsFast = man["fastVerify"]?.GetValue<bool>() == true;
            var eligible = wantsFast && shouldBuild && revision == 37 && string.Equals(processor, "5069-L330ER", StringComparison.OrdinalIgnoreCase)
                && target.Equals("Physical", StringComparison.OrdinalIgnoreCase);
            var fastProof = wantsFast ? new JsonObject { ["eligible"] = eligible, ["used"] = false } : null;
            if (fastProof is not null) report["fastVerify"] = fastProof;
            if (fastProof is not null && !eligible) fastProof["fallbackReason"] = "仅 V37 5069-L330ER Physical Build 启用当前句柄验证";
            if (File.Exists(acd))
            {
                if (man["overwrite"]?.GetValue<bool>() != true) throw new Exception($"{acd} 已存在，manifest 里设 overwrite=true 才覆盖");
                File.Delete(acd);
            }
            var startCreate = Stopwatch.StartNew();
            var warm = s.PrepareAssemblyTemplate is { } prepare
                ? await prepare(acd, processor, name, revision, eligible) : null;
            JsonNode cr;
            if (warm is not null)
            {
                s = warm;
                cr = JsonSerializer.SerializeToNode(new { ok = true, tool = "CreateProject", ms = startCreate.ElapsedMilliseconds,
                    result = new { created = s.ProjectPath, processor, name, revision, warm = true } }, global::AbMcp.Server.J.Opt)!;
            }
            else cr = await J(ProjectTools.CreateProject(s, acd, processor, name, revision));
            if (fastProof is not null) fastProof["warm"] = warm is not null;
            report["create"] = cr;
            if (cr["ok"]!.GetValue<bool>() != true) throw new Exception("新建工程失败：" + cr["error"]);
            var files = new List<(string file, string? xpath, string collision)>();
            foreach (var st in man["steps"]!.AsArray())
            {
                var f = (string)st!["file"]!;
                var xp = (string?)st["xpath"];
                var col = (string?)st["collision"] ?? "overwrite";
                if (Directory.Exists(f)) foreach (var x in Directory.GetFiles(f, "*.L5X").OrderBy(x => x, StringComparer.Ordinal)) files.Add((x, xp, col));
                else files.Add((f, xp, col));
            }
            bool stop = man["stopOnError"]?.GetValue<bool>() == true;
            foreach (var (f, xp, col) in files)
            {
                cancellation.ThrowIfCancellationRequested();
                var r = await J(WriteTools.ImportL5X(s, f, col, xp));
                var ok = r["ok"]!.GetValue<bool>();
                var row = new JsonObject { ["file"] = f, ["ok"] = ok, ["ms"] = r["ms"]?.DeepClone() };
                if (!ok) { failed++; row["error"] = r["error"]?.DeepClone(); row["code"] = r["code"]?.DeepClone(); row["importLog"] = r["importLog"]?.DeepClone(); row["events"] = r["events"]?.DeepClone(); }
                else if (r["result"]?["warnings"] is JsonNode w) row["warnings"] = w.DeepClone();
                steps.Add(row);
                output.WriteLine($"{(ok ? "OK  " : "FAIL")} {Path.GetFileName(f)} {(ok ? "" : r["code"] + " " + Short(r))}");
                if (!ok && stop) break;
            }
            report["importFailed"] = failed;
            cancellation.ThrowIfCancellationRequested();
            var sv = await J(ProjectTools.SaveProject(s));
            report["saved"] = sv["ok"]?.DeepClone();
            if (sv["ok"]?.GetValue<bool>() != true) throw new UserError("装配后的保存失败：" + sv["error"]);
            JsonNode? fastResult = null;
            if (eligible && failed == 0)
            {
                try { fastResult = await TryVerifyCurrentHandleAsync(s, name, revision, fastProof!, cancellation); }
                catch (Exception e) when (e is not OperationCanceledException)
                { fastProof!["fallbackReason"] = e.Message; }
            }
            else if (eligible) fastProof!["fallbackReason"] = "存在导入失败，使用重开的验证路径";

            // 新建句柄曾报告过假通过。只有当次哨兵和恢复都经核对时才省去重开。
            if (fastResult is null && (wantsFast && shouldBuild || man["reopen"]?.GetValue<bool>() != false))
            {
                cancellation.ThrowIfCancellationRequested();
                var closed = await J(ProjectTools.CloseProject(s, false, true));
                if (closed["ok"]?.GetValue<bool>() != true) throw new UserError("重开前关闭失败：" + closed["error"]);
                var op = await J(ProjectTools.OpenProject(s, acd));
                report["reopen"] = op["ok"]?.DeepClone();
                if (op["ok"]?.GetValue<bool>() != true) throw new UserError("装配后的重开失败：" + op["error"]);
            }
            else if (fastResult is not null) report["reopen"] = false;
            if (shouldBuild)
            {
                cancellation.ThrowIfCancellationRequested();
                var v = fastResult ?? await J(VerifyTools.VerifyProject(s, target,
                    man["locate"]?.GetValue<bool>() != false, man["maxBuilds"]?.GetValue<int>() ?? 40));
                report["verify"] = v;
                var built = v["result"]?["built"]?.GetValue<bool>();
                try { report["overview"] = (await J(ReadTools.GetProjectOverview(s)))["result"]?.DeepClone(); } catch (Exception e) { report["overview"] = e.Message; }
                output.WriteLine(built == true ? "BUILD OK" : $"BUILD FAIL {v["result"]?["code"]} {v["result"]?["located"]?["culprit"]?.ToJsonString()}");
            }
        }
        catch (Exception e) { report["exception"] = e.GetType().Name + ": " + e.Message; output.WriteLine("EXCEPTION " + e.Message); }
        finally
        {
            var close = await J(ProjectTools.CloseProject(s, false, true));
            if (close["ok"]?.GetValue<bool>() != true) report["closeError"] = close["error"]?.DeepClone();
            report["ms"] = sw.ElapsedMilliseconds;
            File.WriteAllText(reportPath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            output.WriteLine($"报告 {reportPath}");
        }
        return report;
    }

    static async Task<JsonNode?> TryVerifyCurrentHandleAsync(Session s, string controller, int revision, JsonObject proof,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var original = XDocument.Load(await s.ExportFullAsync());
        var unique = Guid.NewGuid().ToString("N")[..10];
        var name = "FastBuildProbe_" + unique;
        var missing = "UndefinedProbe_" + unique;
        var fragment = s.NewWorkFile("fast_build_probe");
        WriteSentinel(fragment, controller, name, revision, missing);
        var imported = await J(WriteTools.ImportL5X(s, fragment, "discard"));
        proof["sentinelImport"] = imported;
        if (imported["ok"]?.GetValue<bool>() != true)
        {
            proof["fallbackReason"] = "同句柄哨兵导入失败";
            return null;
        }

        cancellation.ThrowIfCancellationRequested();
        var bad = await J(VerifyTools.VerifyProject(s, locate: false));
        proof["sentinelVerify"] = bad;
        var found = bad["result"];
        var code = (string?)found?["code"];
        var hit = found?["staticDiagnostics"]?.AsArray().Any(d =>
            (string?)d?["container"] == "AOI:" + name && (string?)d?["operand"] == missing) == true;
        if (found?["built"]?.GetValue<bool>() != false || code is not ("RxSTX_E_TAG_NOT_FOUND" or "RxCMP_E_OPERAND_TAGNOTFOUND") || !hit)
        {
            proof["fallbackReason"] = "同句柄未以必错哨兵证明真编译";
            return null;
        }

        cancellation.ThrowIfCancellationRequested();
        // The probe AOI was created in memory after the clean ACD was saved.
        var deleted = await J(WriteTools.DeleteComponents(s, global::AbMcp.Server.J.S(new[] { new DeleteSpec("aoi", name) })));
        proof["sentinelRemoval"] = deleted;
        if (deleted["ok"]?.GetValue<bool>() != true)
        {
            proof["fallbackReason"] = "未能清除临时哨兵，改用已保存 ACD 重开";
            return null;
        }
        var restored = XDocument.Load(await s.ExportFullAsync());
        original.Root?.Attribute("ExportDate")?.Remove();
        restored.Root?.Attribute("ExportDate")?.Remove();
        proof["restoredExactly"] = XNode.DeepEquals(original, restored);
        if (proof["restoredExactly"]!.GetValue<bool>() != true)
        {
            proof["fallbackReason"] = "删除哨兵后的完整 L5X 不一致，改用已保存 ACD 重开";
            return null;
        }

        cancellation.ThrowIfCancellationRequested();
        var good = await J(VerifyTools.VerifyProject(s, locate: false));
        if (good["result"]?["built"]?.GetValue<bool>() != true)
        {
            proof["currentHandleVerify"] = good;
            proof["fallbackReason"] = "同句柄正常工程未通过编译，重开后复核";
            return null;
        }
        proof["used"] = true;
        return good;
    }

    internal static void WriteSentinel(string file, string controller, string name, int revision, string missing)
    {
        XElement Parameter(string tag, string dataType, string usage) =>
            new("Parameter", new XAttribute("Name", tag), new XAttribute("TagType", "Base"),
                new XAttribute("DataType", dataType), new XAttribute("Usage", usage),
                new XAttribute("Radix", "Decimal"), new XAttribute("Required", "false"),
                new XAttribute("Visible", "false"), new XAttribute("ExternalAccess", "Read Only"));
        var aoi = new XElement("AddOnInstructionDefinition", new XAttribute("Use", "Target"),
            new XAttribute("Name", name), new XAttribute("Revision", "1.0"), new XAttribute("SoftwareRevision", $"v{revision}.00"),
            new XAttribute("ExecutePrescan", "false"), new XAttribute("ExecutePostscan", "false"),
            new XAttribute("ExecuteEnableInFalse", "false"), new XAttribute("CreatedBy", "sentinel"), new XAttribute("EditedBy", "sentinel"),
            new XElement("Parameters", Parameter("EnableIn", "BOOL", "Input"), Parameter("EnableOut", "BOOL", "Output"),
                Parameter("Y", "DINT", "Output")),
            new XElement("Routines", new XElement("Routine", new XAttribute("Name", "Logic"), new XAttribute("Type", "ST"),
                new XElement("STContent", new XElement("Line", new XAttribute("Number", "0"), new XCData($"Y := {missing};"))))));
        var builder = new L5xBuilder(controller, $"{revision}.00");
        L5xBuilder.Save(builder.Doc("Controller", L5xBuilder.Ctx("AddOnInstructionDefinitions", aoi), controller), file);
    }

    internal static object? CurrentHandleSentinelResult(JsonNode? report, string reportPath)
    {
        var proof = report?["fastVerify"];
        return proof?["used"]?.GetValue<bool>() == true
            ? new { realBuild = true, code = (string?)proof["sentinelVerify"]?["result"]?["code"], report = reportPath }
            : null;
    }

    static string Short(JsonNode r)
    {
        var log = r["importLog"]?.AsArray().FirstOrDefault();
        if (log is not null) return $"L{log["Line"]}:C{log["Column"]} {log["Message"]}";
        return r["error"]?.ToString() ?? "";
    }

    static async Task<JsonNode> J(Task<CallToolResult> t) => JsonNode.Parse(((TextContentBlock)(await t).Content[0]).Text)!;
}
