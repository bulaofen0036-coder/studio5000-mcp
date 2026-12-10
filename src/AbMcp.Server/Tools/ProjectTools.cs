using System.ComponentModel;
using System.Diagnostics;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class ProjectTools
{
    static readonly string[] LdRoots =
    {
        @"D:\Program Files (x86)\Rockwell Software\Studio 5000\Logix Designer",
        @"C:\Program Files (x86)\Rockwell Software\Studio 5000\Logix Designer",
    };

    [McpServerTool(Name = "Bootstrap", ReadOnly = true), Description("开工第一步：报告环境、当前打开的工程和推荐的下一步工具，并给出黄金路径（怎么建/改/验 Logix 工程）。")]
    public static Task<CallToolResult> Bootstrap(Session s) => Tool.Run(s, nameof(Bootstrap), async p =>
    {
        object? project = null;
        if (p is not null)
        {
            var m = await s.ModelAsync();
            project = new
            {
                path = s.ProjectPath, controller = m.ControllerName, processor = m.ProcessorType, revision = m.SoftwareRevision,
                dirty = s.Dirty, programs = m.Programs.Count, controllerTags = m.ControllerTags.Count, changesThisSession = s.Changes.Count,
            };
        }
        return new
        {
            server = "abmcp " + Env.Version + " build " + Serve.Wire.BuildId,
            mode = Env.Mode,
            environment = EnvReport(),
            project,
            next = p is null ? "OpenProject(path) 打开 .ACD/.L5X，或 CreateProject 新建" : "GetProjectOverview 看结构，ReadRoutine 读逻辑",
            goldenPaths = new[]
            {
                "新建：CreateProject（空工程）→ CreateDataType / CreateAoi → CreateTask → CreateProgram → CreateTags → WriteRungs / WriteStRoutine → CheckProject → VerifyProject → SaveProject（典型写法先 ListExamples / GetExample）",
                "改逻辑：ReadRoutine 看现状 → WriteRungs(mode=insert/replace/delete) 或 WriteStRoutine → VerifyProject（失败自动给定位）→ SaveProject",
                "删东西：FindTagUsages 先看引用 → DeleteComponents（有引用默认拒绝）→ VerifyProject",
                "改完一律 VerifyProject 再 SaveProject；SaveProject 前工程只在内存里改",
            },
            guide = "GetAuthoringGuide(topic) 查语法与坑：" + string.Join(" / ", GuideTools.TopicNames),
            longCalls = "CreateProject / OpenProject 冷执行约 330 s；客户端超时后服务端继续执行，过几分钟再调 Bootstrap 看 project 字段，别重调",
        };
    }, needProject: false);

    static object EnvReport()
    {
        var x86 = Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)");
        var versions = LdRoots.Where(Directory.Exists)
            .SelectMany(r => Directory.Exists(Path.Combine(r, "ENU")) ? Directory.GetDirectories(Path.Combine(r, "ENU"), "v*") : Array.Empty<string>())
            .Select(Path.GetFileName).Distinct().ToArray();
        var sdk = LdRoots.Select(r => Path.Combine(Path.GetDirectoryName(r)!, "Logix Designer SDK", "LdSdkServer.exe")).FirstOrDefault(File.Exists);
        return new
        {
            dotnetRootX86 = x86,
            dotnetRootX86Ok = x86 is not null && File.Exists(Path.Combine(x86, "dotnet.exe")) && x86.Contains("(x86)"),
            logixDesignerVersions = versions,
            sdkServer = sdk,
        };
    }

    [McpServerTool(Name = "Doctor", ReadOnly = true), Description("深度体检：环境变量、SDK 服务、Logix Designer 版本，并真调一次 SDK（列 V37 控制器型号）确认 SDK 能用。")]
    public static Task<CallToolResult> Doctor(Session s) => Tool.Run(s, nameof(Doctor), async _ =>
    {
        var sw = Stopwatch.StartNew();
        string sdkCall;
        try { var d = await GetProcessorTypesAsync(37); sdkCall = $"OK：V37 有 {d.Count()} 种控制器型号，用时 {sw.ElapsedMilliseconds} ms"; }
        catch (Exception e) { sdkCall = "失败：" + e.Message; }
        return new { environment = EnvReport(), sdkCall, workDir = s.WorkDir, projectOpen = s.ProjectPath };
    }, needProject: false);

    [McpServerTool(Name = "ListProcessorTypes", ReadOnly = true), Description("列出某个软件版本支持的控制器型号（CreateProject / ChangeControllerType 用）。filter 按子串过滤，如 \"1756-L8\"、\"5069\"。")]
    public static Task<CallToolResult> ListProcessorTypes(Session s,
        [Description("软件主版本，默认 37")] int revision = 37,
        [Description("型号子串过滤，可空")] string? filter = null) => Tool.Run(s, nameof(ListProcessorTypes), async _ =>
    {
        var d = await GetProcessorTypesAsync((uint)revision);
        var names = new List<string>();
        foreach (var kv in d) names.Add(kv.Key);
        if (!string.IsNullOrWhiteSpace(filter)) names = names.Where(n => n.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return new { revision, count = names.Count, types = names };
    }, needProject: false);

    [McpServerTool(Name = "OpenProject"), Description("打开 .ACD、.L5X 或 .L5K 并保留在内存。L5X/L5K 先另存成 ACD（默认同名，已存在需 overwrite=true 或换 acdPath）。常驻模式下本会话再次打开同一工程会复用。冷开约 330 s：客户端先报超时时服务端仍在打开，别重调，过几分钟调 Bootstrap 看 project 字段。")]
    public static Task<CallToolResult> OpenProject(Session s,
        [Description("工程文件绝对路径（.ACD / .L5X / .L5K）")] string path,
        [Description("L5X/L5K 另存成的 ACD 路径，可空")] string? acdPath = null,
        [Description("acdPath 已存在时是否覆盖")] bool overwrite = false) => Tool.Run(s, nameof(OpenProject), async _ =>
    {
        var r = await s.OpenAsync(path, acdPath, overwrite);
        var m = await s.ModelAsync();
        return new { r, controller = m.ControllerName, processor = m.ProcessorType, revision = m.SoftwareRevision, programs = m.Programs.Select(x => x.Name) };
    }, needProject: false);

    [McpServerTool(Name = "CreateProject"), Description("新建空工程（ACD）并打开。建出的工程没有任务和程序，接着用 CreateTask、CreateProgram 搭骨架。processorType 用 ListProcessorTypes 查，如 1756-L85E、5069-L320ER。冷建约 330 s，常驻服务命中预热模板不到 1 s；客户端先报超时时服务端仍在建，别重调，过几分钟调 Bootstrap 看 project 字段。")]
    public static Task<CallToolResult> CreateProject(Session s,
        [Description("新 ACD 的绝对路径，不能已存在")] string path,
        [Description("控制器型号，如 1756-L85E")] string processorType,
        [Description("控制器名（Logix 标识符）")] string name,
        [Description("软件主版本，默认 37")] int revision = 37) => Tool.Run(s, nameof(CreateProject), async _ =>
    {
        Ops.RequireName(name, "控制器名");
        return await s.CreateAsync(path, processorType, name, revision);
    }, needProject: false);

    [McpServerTool(Name = "SaveProject"), Description("保存当前工程到它的 ACD。改动在保存前只在内存里。")]
    public static Task<CallToolResult> SaveProject(Session s) => Tool.Run(s, nameof(SaveProject), async _ =>
    {
        await s.SaveAsync();
        return new { saved = s.ProjectPath };
    });

    [McpServerTool(Name = "SaveProjectAs"), Description("另存当前工程。扩展名 .L5X 或 .L5K 时导出对应格式，工作路径仍是原 ACD；.ACD 时生成新 ACD 副本。")]
    public static Task<CallToolResult> SaveProjectAs(Session s,
        [Description("目标绝对路径（.ACD / .L5X / .L5K）")] string path,
        [Description("目标存在时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(SaveProjectAs), async p =>
    {
        if (File.Exists(path) && !overwrite) throw new UserError($"目标已存在：{path}（overwrite=true 覆盖）");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await p!.SaveAsAsync(path, overwrite);
        return new { savedAs = path, workingFile = s.ProjectPath };
    });

    [McpServerTool(Name = "CloseProject"), Description("关闭当前工程。有未保存改动时默认拒绝，save=true 先保存，discard=true 丢弃改动。")]
    public static Task<CallToolResult> CloseProject(Session s, bool save = false, bool discard = false) => Tool.Run(s, nameof(CloseProject), async _ =>
    {
        var path = s.ProjectPath;
        if (s.Dirty && !save && !discard) throw new UserError("工程有未保存的改动。传 save=true 保存后关闭，或 discard=true 丢弃。");
        if (save) await s.SaveAsync();
        await s.CloseAsync();
        return new { closed = path, saved = save };
    });

    [McpServerTool(Name = "ConvertProject"), Description("把旧版本工程（ACD/L5X）转换到目标版本，结果写到 outPath（.ACD）。不影响当前打开的工程。")]
    public static Task<CallToolResult> ConvertProject(Session s,
        [Description("源工程绝对路径")] string path,
        [Description("目标版本，默认 37")] int targetRevision,
        [Description("输出 ACD 绝对路径")] string outPath) => Tool.Run(s, nameof(ConvertProject), async _ =>
    {
        if (File.Exists(outPath)) throw new UserError($"输出已存在：{outPath}");
        var src = path;
        var tmp = s.Work("convert_src" + Path.GetExtension(path));
        File.Copy(path, tmp, true);   // ConvertAsync 会就地改文件，先拷到工作区
        var sw = Stopwatch.StartNew();
        LogixProject converted;
        try { converted = await ConvertAsync(tmp, targetRevision, s.Events); }
        finally { s.RecordProjectLoad?.Invoke(sw.ElapsedMilliseconds); }
        using var p = converted;
        await p.SaveAsAsync(outPath, true);
        return new { converted = outPath, from = src, targetRevision };
    }, needProject: false);

    [McpServerTool(Name = "ChangeControllerType"), Description("更换当前工程的控制器型号（如 1756-L85E → 1756-L83E）。")]
    public static Task<CallToolResult> ChangeControllerType(Session s, [Description("新型号")] string processorType) => Tool.Run(s, nameof(ChangeControllerType), async p =>
    {
        await p!.ChangeControllerTypeAsync(processorType);
        s.MarkChanged("controllerType", null, null, processorType);
        var m = await s.ModelAsync();
        return new { processor = m.ProcessorType };
    });

    [McpServerTool(Name = "CommPath"), Description("读/写工程里保存的通信路径（下载用，如 AB_ETHIP-1\\192.168.1.10）。path 为空只读。本机 FT Linx 以太网驱动名是 AB_ETHIP-1。")]
    public static Task<CallToolResult> CommPath(Session s, [Description("新路径，空=只读")] string? path = null) => Tool.Run(s, nameof(CommPath), async p =>
    {
        if (!string.IsNullOrWhiteSpace(path)) { await p!.SetCommunicationsPathAsync(path); s.MarkChanged("commPath", null, null, path); }
        return new { commPath = await p!.GetCommunicationsPathAsync() };
    });
}
