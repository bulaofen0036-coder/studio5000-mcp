using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Serve;

public sealed class ToolCatalog
{
    readonly Dictionary<string, MethodInfo> _methods;
    static readonly MethodInfo ResidentAssemble = typeof(ResidentAssembly).GetMethod(nameof(ResidentAssembly.AssembleProgram))!;
    public IReadOnlyList<ModelContextProtocol.Protocol.Tool> Tools { get; }
    public bool Contains(string name) => _methods.ContainsKey(name) || ControlTools.Descriptors.Any(tool => tool.Name == name);
    public ToolCatalog()
    {
        using var services = new ServiceCollection().AddSingleton<Session>().BuildServiceProvider();
        var authored = typeof(Session).Assembly.GetTypes()
            .Where(t => t.IsDefined(typeof(McpServerToolTypeAttribute), false))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Where(m => m.IsDefined(typeof(McpServerToolAttribute), false))
            .Select(m =>
            {
                if (!m.IsStatic) throw new InvalidOperationException($"服务目录需要为实例工具 {m.DeclaringType?.Name}.{m.Name} 配置创建方式。");
                return (Method: m, Descriptor: McpServerTool.Create(m, options: new() { Services = services }).ProtocolTool);
            }).ToArray();
        _methods = authored.ToDictionary(t => t.Descriptor.Name, t => t.Method, StringComparer.Ordinal);
        Tools = authored.Select(t => t.Descriptor).Concat(ControlTools.Descriptors).ToArray();
    }
    public async Task<CallToolResult> InvokeAsync(Session session, string name, Dictionary<string, JsonElement>? arguments)
    {
        if (!_methods.TryGetValue(name, out var method)) throw new UserError($"未知工具：{name}");
        if (name == nameof(ResidentAssembly.AssembleProgram))
        {
            if (session.ValidateOutputPath is null) throw new UserError("装配需要独立的服务内工作槽。");
            method = ResidentAssemble;
        }
        var args = arguments ?? new();
        var parameters = method.GetParameters();
        if (args.Keys.Any(k => !parameters.Any(p => p.ParameterType != typeof(Session) && p.Name == k)))
            throw new UserError("工具参数含未知字段");
        var values = parameters.Select(p => p.ParameterType == typeof(Session) ? (object?)session
            : args.TryGetValue(p.Name!, out var value)
                ? value.ValueKind == JsonValueKind.Null && new NullabilityInfoContext().Create(p).ReadState == NullabilityState.NotNull
                    ? throw new UserError($"参数不能为 null：{p.Name}")
                    : JsonSerializer.Deserialize(value, p.ParameterType, Wire.Input)
                : p.HasDefaultValue ? p.DefaultValue : throw new UserError($"缺少参数：{p.Name}")).ToArray();
        object? result;
        try { result = method.Invoke(null, values); }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
        if (result is Task<CallToolResult> task) return await task;
        if (result is Task other)
        {
            await other;
            result = other.GetType().GetProperty("Result")?.GetValue(other);
        }
        return result switch
        {
            CallToolResult call => call,
            string content => Tool.Text(content, false),
            _ => Tool.Text(J.S(new { ok = true, tool = name, result }), false),
        };
    }
}
