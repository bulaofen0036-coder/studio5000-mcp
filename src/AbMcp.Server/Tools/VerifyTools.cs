using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class VerifyTools
{
    [McpServerTool(Name = "CheckProject", ReadOnly = true), Description("离线静态检查（不调编译器，毫秒级）：未定义标签/成员、未知指令、操作数个数/类型、ST 块配对、JSR 目标缺失等，给出程序/例程/梯级号/行号。可限定 program/routine。")]
    public static Task<CallToolResult> CheckProject(Session s, [Description("程序名，可空")] string? program = null, [Description("例程名，可空")] string? routine = null,
        [Description("AOI 名，可空")] string? aoi = null,
        [Description("分页起点")] int offset = 0, [Description("每页条数")] int limit = 200) => Tool.Run(s, nameof(CheckProject), async _ =>
    {
        var m = await s.ModelAsync();
        if (program is not null && m.FindProgram(program) is null) throw new UserError($"没有程序 {program}");
        if (program is not null && routine is not null && m.FindRoutine(program, routine) is null) throw new UserError($"没有例程 {program}/{routine}");
        if (aoi is not null && m.FindAoi(aoi) is null) throw new UserError($"没有 AOI {aoi}");
        var r = StaticChecker.Check(m, new CheckScope(program, routine, aoi));
        return new
        {
            errors = r.Diagnostics.Count(d => d.Severity == "error"), warnings = r.Diagnostics.Count(d => d.Severity == "warning"),
            total = r.Diagnostics.Count, offset, truncated = r.Diagnostics.Count > offset + limit,
            r.RoutinesChecked, r.RungsChecked, r.StLinesChecked, r.Skipped, diagnostics = r.Diagnostics.Skip(offset).Take(limit),
        };
    });

    [McpServerTool(Name = "VerifyProject"), Description("""
        调用 Logix Designer SDK Build 校验工程，结果见 result.built，是否真编译见 result.realCompile。
        - 普通控制器（5069/1756 等）：直接调用原生 SDK Build（realCompile=true, proxyCompile=false）。
        - 1769（CompactLogix 5370）：SDK 原生 Build 为空操作；默认（proxyOn1769=true）自动把业务逻辑导入临时 5069-L330ER 代理工程执行「必错哨兵 + 真编译」，不修改原工程，返回中标明 proxyCompile=true 与代理型号。若传 proxyOn1769=false，则明确返回 realCompile=false 及原因。
        失败时 SDK 只给错误码；本工具会自动：①附上静态检查命中的位置；②locate=true 时用「把例程/梯级临时换成空/NOP 再编译」的二分法，用真编译器定位到具体例程和梯级（RLL）或例程（ST），结束后原样恢复。二分要另开一份工程副本，冷加载要几分钟，所以默认关：先看返回的静态检查位置，定位不了再用 locate=true 或 LocateBuildError。
        target：Physical（默认）/ Echo。
        """)]
    public static Task<CallToolResult> VerifyProject(Session s, [Description("Physical / Echo")] string target = "Physical",
        [Description("失败时用真编译器二分定位（要开副本，耗时几分钟）")] bool locate = false, [Description("二分最多编译次数")] int maxBuilds = 40,
        [Description("1769 控制器时是否自动改走 5069 代理真编译 + 必错哨兵（默认 true）")] bool proxyOn1769 = true) => Tool.Run(s, nameof(VerifyProject), async p =>
    {
        var tgt = target.Equals("Echo", StringComparison.OrdinalIgnoreCase) ? RequestedBuildTarget.EchoController : RequestedBuildTarget.PhysicalController;
        var sw = Stopwatch.StartNew();
        var m = await s.ModelAsync();
        var processor = m.ProcessorType;

        if (ProxyCompileHelper.IsNoOpBuildProcessor(processor))
        {
            if (!proxyOn1769)
            {
                return (object)new
                {
                    built = true,
                    processor,
                    realCompile = false,
                    proxyCompile = false,
                    realCompileReason = "1769 (CompactLogix 5370) 的 SDK 原生 Build 为空操作，未执行真实编译（传 proxyOn1769=true 可自动走 5069 代理真编译 + 必错哨兵）。",
                    target = tgt.ToString(),
                    ms = sw.ElapsedMilliseconds,
                };
            }
            return await VerifyVia5069ProxyAsync(s, m, tgt, locate, maxBuilds, sw);
        }

        var first = await Locator.TryBuild(p!, tgt);
        s.Events.Take();
        if (first is null)
            return new
            {
                built = true,
                processor,
                realCompile = true,
                proxyCompile = false,
                target = tgt.ToString(),
                ms = sw.ElapsedMilliseconds,
            };
        var stat = StaticChecker.Check(m);
        object? located = null;
        if (locate) located = await new Locator(s, tgt, maxBuilds).RunAsync(first);
        return new
        {
            built = false,
            processor,
            realCompile = true,
            proxyCompile = false,
            target = tgt.ToString(),
            error = first,
            code = Tool.SdkCode(first),
            hint = Hints.For(first),
            staticErrorCount = stat.Diagnostics.Count(d => d.Severity == "error"),
            staticDiagnostics = stat.Diagnostics.Where(d => d.Severity == "error").Take(50),
            located,
            ms = sw.ElapsedMilliseconds,
        };
    });

    static async Task<object> VerifyVia5069ProxyAsync(Session s, ProjectModel sourceModel, RequestedBuildTarget tgt,
        bool locate, int maxBuilds, Stopwatch sw)
    {
        const string proxyProcessor = ProxyCompileHelper.DefaultProxyProcessor;
        var proxyName = "Proxy5069_" + Guid.NewGuid().ToString("N")[..6];
        var proxyAcd = s.NewWorkFile("proxy5069", ".ACD");
        var proxyPlan = ProxyCompileHelper.Build5069ProxyImportDoc(sourceModel.Doc, proxyName, proxyProcessor);
        var importFile = s.NewWorkFile("proxy5069_imp", ".L5X");
        L5xBuilder.Save(proxyPlan.ProxyFragmentDoc, importFile);

        Session? proxySession = null;
        bool ownedSession = false;
        try
        {
            if (s.PrepareAssemblyTemplate is { } prepare)
                proxySession = await prepare(proxyAcd, proxyProcessor, proxyName, 37, false);
            if (proxySession is null)
            {
                proxySession = new Session();
                ownedSession = true;
                await proxySession.CreateAsync(proxyAcd, proxyProcessor, proxyName, 37);
            }
            var pp = proxySession.RequireProject();

            // 若源 1769 工程的控制器名和模板不同，按代理会话实际控制器名重写 Context Name
            var actualCtrlName = (await proxySession.ModelAsync()).ControllerName;
            if (!string.Equals(actualCtrlName, proxyName, StringComparison.OrdinalIgnoreCase))
            {
                proxyPlan = ProxyCompileHelper.Build5069ProxyImportDoc(sourceModel.Doc, actualCtrlName, proxyProcessor);
                L5xBuilder.Save(proxyPlan.ProxyFragmentDoc, importFile);
            }

            await pp.PartialImportFromXmlFileAsync("Controller", importFile, ImportCollisionOptions.OverwriteOnColl);
            proxySession.InvalidateModel();

            // 1) 必错哨兵：证明代理编译器确实在执行真编译
            var unique = Guid.NewGuid().ToString("N")[..8];
            var sentinelAoi = "ProxySentinel_" + unique;
            var missingTag = "UndefinedSentinel_" + unique;
            var sentinelFile = proxySession.NewWorkFile("proxy_sentinel", ".L5X");
            Assemble.WriteSentinel(sentinelFile, actualCtrlName, sentinelAoi, 37, missingTag);
            await pp.PartialImportFromXmlFileAsync("Controller", sentinelFile, ImportCollisionOptions.OverwriteOnColl);
            var sentinelErr = await Locator.TryBuild(pp, tgt);
            proxySession.Events.Take();
            var sentinelCode = sentinelErr is null ? null : Tool.SdkCode(sentinelErr);
            bool sentinelVerified = sentinelErr is not null && sentinelCode is "RxSTX_E_TAG_NOT_FOUND" or "RxCMP_E_OPERAND_TAGNOTFOUND";

            // 删除哨兵 AOI
            var delBuilder = new L5xBuilder(actualCtrlName, "37.00");
            var delFile = proxySession.NewWorkFile("proxy_sentinel_del", ".L5X");
            L5xBuilder.Save(delBuilder.Delete([new DeleteSpec("aoi", sentinelAoi)]), delFile);
            await pp.PartialImportFromXmlFileAsync("Controller", delFile, ImportCollisionOptions.OverwriteOnColl);
            proxySession.InvalidateModel();

            if (!sentinelVerified)
            {
                return new
                {
                    built = false,
                    processor = sourceModel.ProcessorType,
                    realCompile = false,
                    proxyCompile = true,
                    proxyProcessor,
                    sentinelVerified = false,
                    sentinelCode,
                    realCompileReason = $"1769 代理编译未能通过必错哨兵验证（期望 RxSTX_E_TAG_NOT_FOUND，实际：{sentinelCode ?? "未报错"}）。",
                    proxyStrippedModules = proxyPlan.StrippedModules,
                    target = tgt.ToString(),
                    ms = sw.ElapsedMilliseconds,
                };
            }

            // 2) 对导入后的业务逻辑执行真编译
            var buildErr = await Locator.TryBuild(pp, tgt);
            proxySession.Events.Take();
            var reason = $"1769 (CompactLogix 5370) 的 SDK 原生 Build 为空操作；已自动通过 {proxyProcessor} 代理工程完成真编译并通过必错哨兵验证（{sentinelCode}）。";

            if (buildErr is null)
            {
                return new
                {
                    built = true,
                    processor = sourceModel.ProcessorType,
                    realCompile = true,
                    proxyCompile = true,
                    proxyProcessor,
                    sentinelVerified = true,
                    sentinelCode,
                    realCompileReason = reason,
                    proxyStrippedModules = proxyPlan.StrippedModules,
                    target = tgt.ToString(),
                    ms = sw.ElapsedMilliseconds,
                };
            }

            var stat = StaticChecker.Check(sourceModel);
            object? located = null;
            if (locate) located = await new Locator(proxySession, tgt, maxBuilds).RunAsync(buildErr);
            return new
            {
                built = false,
                processor = sourceModel.ProcessorType,
                realCompile = true,
                proxyCompile = true,
                proxyProcessor,
                sentinelVerified = true,
                sentinelCode,
                realCompileReason = reason,
                proxyStrippedModules = proxyPlan.StrippedModules,
                target = tgt.ToString(),
                error = buildErr,
                code = Tool.SdkCode(buildErr),
                hint = Hints.For(buildErr),
                staticErrorCount = stat.Diagnostics.Count(d => d.Severity == "error"),
                staticDiagnostics = stat.Diagnostics.Where(d => d.Severity == "error").Take(50),
                located,
                ms = sw.ElapsedMilliseconds,
            };
        }
        finally
        {
            if (proxySession is not null)
            {
                try { await proxySession.CloseAsync(); } catch { }
                if (ownedSession) { try { await proxySession.DisposeAsync(); } catch { } }
            }
            try { if (File.Exists(proxyAcd)) File.Delete(proxyAcd); } catch { }
        }
    }

    [McpServerTool(Name = "LocateBuildError"), Description("只做真编译器二分定位（前提：当前编译失败）。逐步把例程清空、把梯级换成 NOP 再编译，找出第一个出错的例程和梯级，结束后全部恢复原样（会回读核对）。1769 控制器原生 Build 为空操作，请改用 VerifyProject(locate=true, proxyOn1769=true)。")]
    public static Task<CallToolResult> LocateBuildError(Session s, [Description("Physical / Echo")] string target = "Physical", [Description("最多编译次数")] int maxBuilds = 40) =>
        Tool.Run(s, nameof(LocateBuildError), async p =>
        {
            var m = await s.ModelAsync();
            if (ProxyCompileHelper.IsNoOpBuildProcessor(m.ProcessorType))
                return (object)new
                {
                    built = true,
                    processor = m.ProcessorType,
                    realCompile = false,
                    proxyCompile = false,
                    realCompileReason = "1769 (CompactLogix 5370) 的 SDK 原生 Build 为空操作，无法直接二分定位；请调用 VerifyProject(locate=true, proxyOn1769=true) 通过 5069 代理真编译并定位。",
                };
            var tgt = target.Equals("Echo", StringComparison.OrdinalIgnoreCase) ? RequestedBuildTarget.EchoController : RequestedBuildTarget.PhysicalController;
            var first = await Locator.TryBuild(p!, tgt);
            if (first is null) return new { built = true, processor = m.ProcessorType, realCompile = true, note = "当前能编译通过，没有可定位的错误" };
            return await new Locator(s, tgt, maxBuilds).RunAsync(first);
        });
}

