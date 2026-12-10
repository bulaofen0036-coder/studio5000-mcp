using System.ComponentModel;
using System.Text;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class FlowTools
{
    [McpServerTool(Name = "ImportPointList"), Description("""
        从本地 CSV（UTF-8）或 xlsx（首张工作表）导入 5069 本地 I/O 点表。列名：位号、描述、类型、模块型号、槽号、通道、量程下限、量程上限、单位。
        类型为 DI/DO/AI/AO；槽号从 1 起，通道从 0 起；模块型号可留空，依次使用 5069-IB16、5069-OB16、5069-IF8、5069-OF8。
        建立控制器别名，描述为空时使用位号、类型和地址；AI/AO 建 <位号>_EUMin、<位号>_EUMax 两个 REAL 标签存工程量程初值，单位写入描述。
        默认预览拟建模块、标签和逐行冲突。仅在 dryRun=false 且 canApply=true 时导入并回读。
        示例：{"path":"D:\\bench\\points.csv","dryRun":true}
        """)]
    public static Task<CallToolResult> ImportPointList(Session s,
        [Description("点表绝对路径（.csv / .xlsx）")] string path,
        [Description("预览计划和冲突，默认 true")] bool dryRun = true) => Tool.Run(s, nameof(ImportPointList), async _ =>
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetExtension(path).ToLowerInvariant() is not (".csv" or ".xlsx"))
            throw new UserError("path 须为 .csv 或 .xlsx 的绝对路径。");
        var rows = PointList.Read(path);
        var model = await s.ModelAsync();
        var plan = PointList.Plan(model, rows);
        var canApply = plan.Conflicts.Count == 0;
        object? import = null;
        if (!dryRun && canApply)
        {
            var fragment = PointList.Fragment(model, plan);
            try
            {
                import = await Ops.ImportFragment(s, fragment, "points", overwrite: false);
            }
            catch (Exception error)
            {
                // Native import can report a partial change. The next read must export fresh state.
                s.InvalidateModel();
                if (Tool.SdkCode(error.Message) is not "XMLSrv_E_IMPORT_ABORTED_NO_CHANGES")
                    s.MarkChanged("importPointList", null, null, "SDK 返回失败，需核对工程状态");
                throw;
            }
            s.MarkChanged("importPointList", null, null, $"{plan.Modules.Count} 个模块、{plan.Tags.Count} 个标签");
            var discrepancies = PointList.ReadbackErrors(await s.ModelAsync(), plan);
            if (discrepancies.Count > 0)
                throw new UserError("导入已写入工程，但回读与计划不符：" + string.Join(" ", discrepancies));
        }
        return new
        {
            dryRun, canApply, applied = !dryRun && canApply, rows = rows.Count,
            plan.Modules, tags = plan.Tags.Select(tag => new { tag.Name, tag.DataType, tag.AliasFor, tag.Description, tag.Value }),
            plan.Conflicts, import,
        };
    });

    [McpServerTool(Name = "ExportProjectReport", ReadOnly = true), Description("""
        从当前工程模型生成 Markdown 报告，包含控制器固件、任务/程序/例程、I/O 点位、标签初值、UDT/AOI 接口及各例程读写摘要。
        输出到新的 .md 文件。示例：{"outPath":"D:\\bench\\project.md"}
        """)]
    public static Task<CallToolResult> ExportProjectReport(Session s,
        [Description("新 Markdown 文件的绝对路径")] string outPath) => Tool.Run(s, nameof(ExportProjectReport), async _ =>
    {
        if (!Path.IsPathFullyQualified(outPath) || !Path.GetExtension(outPath).Equals(".md", StringComparison.OrdinalIgnoreCase))
            throw new UserError("outPath 须为 .md 文件的绝对路径。");
        outPath = Path.GetFullPath(outPath);
        s.ValidateOutputPath?.Invoke(outPath);
        if (File.Exists(outPath)) throw new UserError($"报告文件已存在：{outPath}");
        var model = await s.ModelAsync();
        var report = ProjectReport.Create(model, ProjectUsage.Scan(model));
        using var output = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(output, new UTF8Encoding(false));
        await writer.WriteAsync(report);
        return new { outPath, controller = model.ControllerName, characters = report.Length };
    });

    [McpServerTool(Name = "CheckProjectHealth", ReadOnly = true), Description("""
        扫描当前工程的重复 OTE、标签读写、I/O 别名描述、超长/空例程、未排程程序及未调用 AOI，并返回位置和处理建议。
        maxRungs、maxStLines、maxGraphElements 分别设置 RLL 梯级、ST 行数、FBD/SFC 元素数阈值。示例：{"maxRungs":150,"maxStLines":500}
        """)]
    public static Task<CallToolResult> CheckProjectHealth(Session s,
        [Description("单个 RLL 例程的最大梯级数")] int maxRungs = 150,
        [Description("单个 ST 例程的最大行数")] int maxStLines = 500,
        [Description("单个 FBD/SFC 例程的最大元素数")] int maxGraphElements = 250) => Tool.Run(s, nameof(CheckProjectHealth), async _ =>
    {
        if (maxRungs < 1 || maxStLines < 1 || maxGraphElements < 1) throw new UserError("例程阈值必须为正整数。");
        var model = await s.ModelAsync();
        var findings = ProjectHealth.Check(model, ProjectUsage.Scan(model), maxRungs, maxStLines, maxGraphElements);
        return new { count = findings.Count, maxRungs, maxStLines, maxGraphElements, coverage = ProjectHealth.Coverage, findings };
    });
}
