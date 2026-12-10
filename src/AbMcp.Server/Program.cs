// abmcp —— Studio 5000 Logix Designer V37 的 MCP 服务端（stdio）。
// 直接调用本机 Logix Designer SDK 2.0（CSClient），工程常驻内存：打开一次约 30 秒，之后每个操作毫秒到秒级。
// 用法：abmcp            作为 MCP 服务端（stdio）
//       abmcp serve      常驻服务（工程句柄常驻，FIFO 串行执行 SDK 调用）
using AbMcp.Server;
using AbMcp.Server.Serve;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

Env.Fix();

if (args.FirstOrDefault() == "serve") { Env.Mode = "resident-service（常驻服务，有预热模板）"; return PipeServer.Run(args[1..]); }

if (args.Length > 0 && args[0] == "assemble") return await Assemble.RunAsync(args.Skip(1).ToArray());
if (args.Length > 0 && args[0] == "proc") return await Assemble.ProcAsync(args.Skip(1).ToArray());
// abmcp export <ACD> <xpath> <输出.L5X> [<xpath> <输出.L5X> …]：只读打开，局部导出（核对导入后的真实内容，例如 AOI 默认值有没有落地）
if (args.Length > 0 && args[0] == "export")
{
    if (args.Length < 4 || (args.Length - 2) % 2 != 0) { Console.Error.WriteLine("用法：abmcp export <ACD> <xpath> <输出.L5X> [<xpath> <输出.L5X> …]"); return 2; }
    await using var es = new Session();
    await es.OpenAsync(args[1], null, false);
    for (int i = 2; i + 1 < args.Length; i += 2) { await es.RequireProject().PartialExportToXmlFileAsync(args[i], args[i + 1]); Console.WriteLine($"OK {args[i]} -> {args[i + 1]}"); }
    return 0;
}

bool inProcess = args.Contains("--in-process", StringComparer.Ordinal);
var builder = Host.CreateApplicationBuilder(args.Where(arg => arg != "--in-process").ToArray());
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var mcp = builder.Services
    .AddMcpServer(o => { o.ServerInfo = new() { Name = "abmcp", Version = Env.Version }; o.ServerInstructions = Env.ServerInstructions; })
    .WithStdioServerTransport()
    // 冷开/冷建工程约 330 s：客户端带 progressToken 时每 15 s 发一次进度心跳，支持「收到进度就重置超时」的客户端不会中途超时。
    .WithRequestFilters(f => f.AddCallToolFilter(next => async (ctx, ct) =>
    {
        if (ctx.Params?.ProgressToken is not { } token) return await next(ctx, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var name = ctx.Params.Name;
        var beat = Task.Run(async () =>
        {
            var started = DateTime.UtcNow;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    var s = (int)(DateTime.UtcNow - started).TotalSeconds;
                    await ctx.Server.NotifyProgressAsync(token, new ModelContextProtocol.ProgressNotificationValue { Progress = s, Message = $"{name} 仍在执行，已用 {s} s（冷开工程约 330 s）" }, cancellationToken: stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        });
        try { return await next(ctx, ct); }
        finally { stop.Cancel(); await beat; }
    }));
await using var client = inProcess ? null : new PipeClient();
if (client is null)
{
    builder.Services.AddSingleton<Session>();
    mcp.WithToolsFromAssembly();
}
else
{
    var catalog = new ToolCatalog();
    // 后台预连：MCP 主机先起来，服务没就绪时本地只读工具照样能答；首个需要服务的调用会等这次连接
    _ = Task.Run(async () =>
    {
        try { await client.StartAsync(CancellationToken.None); }
        catch (Exception e) { Console.Error.WriteLine($"abmcp serve 初次连接失败：{e.Message}"); }
    });
    mcp.WithListToolsHandler((_, _) => ValueTask.FromResult(new ModelContextProtocol.Protocol.ListToolsResult { Tools = catalog.Tools.ToArray() }))
        .WithCallToolHandler(async (request, ct) =>
        {
            // 只读、不碰工程的查询在前端本地回答：不排在常驻服务里 5 分钟的开工程后面
            if (LocalTools.TryCall(request.Params!.Name, request.Params.Arguments) is { } local) return local;
            var result = await client.CallAsync(request.Params!.Name, request.Params.Arguments?.ToDictionary(), ct);
            if (client.Warning is { } w && request.Params.Name == "Bootstrap")
                result.Content.Add(new ModelContextProtocol.Protocol.TextContentBlock { Text = "注意：" + w });
            return result;
        });
}
await builder.Build().RunAsync();
return 0;

namespace AbMcp.Server
{
    public static class Env
    {
        public const string Version = "0.1.0";
        public const string DotnetX86 = @"C:\Program Files (x86)\dotnet";
        /// <summary>工具实际运行的进程模式，Bootstrap 报给客户端（预热只在常驻服务里有）。</summary>
        public static string Mode { get; set; } = "in-process（单进程，没有预热，冷建/冷开约 330 s）";

        /// <summary>客户端 initialize 时下发的上手说明：第一次用的 AI 不看源码也能走对主路径。</summary>
        public const string ServerInstructions = """
abmcp：Studio 5000 Logix Designer V37 离线工程 MCP（Logix Designer SDK）。在线功能（下载、上载、在线监控）不在本服务范围。
1. 开工先调 Bootstrap：环境、当前打开的工程、推荐的下一步工具和黄金路径；环境报错用 Doctor。
2. 建或开工程：CreateProject / OpenProject（.ACD/.L5X/.L5K）。冷开或冷建一次工程约 330 s，之后工具调用和真编译只要 1–3 s，所以一批活只开一次。默认常驻服务模式下 CreateProject 命中预热模板时不到 1 s（Bootstrap 的 mode 字段显示模式；--in-process 模式没有预热）。客户端单次调用超时短于 6 分钟时会先报超时，服务端照常建完并保持工程打开：不要重调，等几分钟后调 Bootstrap，project 字段出现即可接着写。新建的工程是空的（没有任务和程序），先 CreateTask 再 CreateProgram。
3. 写入顺序：CreateStringType/CreateDataType → CreateAoi → CreateTags → CreateTask/CreateProgram/CreateRoutine → WriteRungs（梯形图）/ WriteStRoutine（ST）/ WriteFbdRoutine / WriteSfcRoutine。写之前用 GetAuthoringGuide(topic) 和 GetInstructionInfo 看格式；典型工程（启停、正反转、星三角、模拟量报警、PID、阀门 AOI、顺序控制、天车行走等）先 ListExamples / GetExample 照抄。
4. V37 梯形图必须用新助记符 MOVE、EQ/NE/LT/LE/GT/GE、LIMIT、TRUNC（旧名 MOV、EQU、GRT、LIM 编译失败）；分支写成 [A,B]；梯形图里调用 AOI 时，操作数为实例加全部 Required 参数，按定义顺序。
5. 验证：CheckProject（静态检查，毫秒级）→ VerifyProject（真编译）→ 失败时用 LocateBuildError 定位到梯级 → SaveProject。1769（CompactLogix 5370）上 VerifyProject 不做真编译，要换 5069 代理编译，带必错哨兵。
6. 整批导入用 AssembleProgram（manifest 加 "fastVerify": true 可省去重开）；旧版本工程升到 V37 用 ConvertProject。
7. RenameTag、ReplaceInLogic 默认只预览（dryRun），核对结果后再执行；执行后自动跑静态检查。
""";

        /// <summary>SDK 会拉起 32 位 LdSdkServer.exe，它靠 DOTNET_ROOT(x86) 找 32 位 .NET；指错会卡 100 秒后报 hostfxr 0x800700C1。</summary>
        public static void Fix()
        {
            var x86 = Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)");
            if (string.IsNullOrEmpty(x86) || !File.Exists(Path.Combine(x86, "dotnet.exe")) || !x86.Contains("(x86)"))
                if (Directory.Exists(DotnetX86)) Environment.SetEnvironmentVariable("DOTNET_ROOT(x86)", DotnetX86);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")) && Directory.Exists(@"C:\Program Files\dotnet"))
                Environment.SetEnvironmentVariable("DOTNET_ROOT", @"C:\Program Files\dotnet");
        }
    }
}
