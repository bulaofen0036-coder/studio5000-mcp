using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Serve;

// Descriptors use the same MCP schema generator as the original tools.
internal static class ControlTools
{
    [McpServerTool(Name = nameof(ServerStatus), ReadOnly = true), Description("查看常驻服务运行时长、FIFO 队列及累计 SDK 耗时。返回本会话有权访问的工程槽。")]
    public static void ServerStatus() { }

    [McpServerTool(Name = nameof(ShareProject)), Description("生成当前工程槽的邀请凭据。发给另一个会话后对方可以显式 AttachProject。")]
    public static void ShareProject() { }

    [McpServerTool(Name = nameof(AttachProject)), Description("使用工程所有者发出的邀请加入热工程槽。附加会话可以读写，CloseProject 仅解除自身附加。")]
    public static void AttachProject([Description("ShareProject 返回的邀请")] string invitation) { }

    [McpServerTool(Name = nameof(ResetProject)), Description("把当前热工程另存到全新的 ACD 路径，并把该路径设为后续保存目标。保留当前内容。")]
    public static void ResetProject([Description("尚不存在的新 ACD 绝对路径")] string path) { }

    [McpServerTool(Name = nameof(ConfigureWarmTemplates)), Description("""
        配置常驻服务的空闲预热模板型号列表与模板名（持久化到服务状态文件）。
        - 不传或传空数组 [] 到 processors 时，自动按「最近使用的控制器型号」预热；
        - 传入如 ["5069-L320ER","1756-L85E"] 时，空闲时按顺序预热这些型号（不与真实 SDK 请求抢占）。
        """)]
    public static void ConfigureWarmTemplates(
        [Description("显式预热型号 JSON 字符串数组，如 [\"5069-L320ER\",\"1756-L85E\"]；传 [] 恢复自动按最近使用预热；不传则保持不变")] string? processors = null,
        [Description("预热模板控制器名（可选，默认 AbMcp_Template）")] string? warmName = null,
        [Description("true=立即释放不符合新目标列表的已就绪预热模板")] bool clearUnused = false) { }

    public static IReadOnlyList<ModelContextProtocol.Protocol.Tool> Descriptors { get; } =
        typeof(ControlTools).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.IsDefined(typeof(McpServerToolAttribute), false))
            .Select(m => McpServerTool.Create(m).ProtocolTool).ToArray();
}
