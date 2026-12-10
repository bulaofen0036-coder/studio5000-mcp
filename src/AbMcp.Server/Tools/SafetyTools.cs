using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class SafetyTools
{
    [McpServerTool(Name = "GetSafetySignature", ReadOnly = true), Description("读取 GuardLogix 的安全签名。")]
    public static Task<CallToolResult> GetSafetySignature(Session s) => Tool.Run(s, nameof(GetSafetySignature), async p =>
    {
        await RequireSafety(s);
        var signature = await ReadSignature(p!);
        return new { signature, present = signature is not null };
    });

    [McpServerTool(Name = "GenerateSafetySignature"), Description("调用 GuardLogix SDK 生成安全签名。V37 SDK 文档要求工程处于 Online，由原生 SDK 判断。")]
    public static Task<CallToolResult> GenerateSafetySignature(Session s) => Tool.Run(s, nameof(GenerateSafetySignature), async p =>
    {
        await RequireSafety(s);
        await p!.GenerateSafetySignatureAsync();
        s.MarkChanged("safety", null, null, "generate signature");
        var signature = await ReadSignature(p) ?? throw new UserError("SDK 生成后未回读到安全签名");
        return new { signature, present = true };
    });

    [McpServerTool(Name = "DeleteSafetySignature"), Description("删除 GuardLogix 安全签名。必须明确传 confirm=true。")]
    public static Task<CallToolResult> DeleteSafetySignature(Session s, bool confirm = false) =>
        Tool.Run(s, nameof(DeleteSafetySignature), async p =>
        {
            if (!confirm) throw new UserError("删除安全签名须传 confirm=true");
            await RequireSafety(s);
            await p!.DeleteSafetySignatureAsync();
            s.MarkChanged("safety", null, null, "delete signature");
            var signature = await ReadSignature(p);
            if (signature is not null) throw new UserError("SDK 删除后仍可读到安全签名");
            return new { present = false };
        });

    [McpServerTool(Name = "GetSafetyLockState", ReadOnly = true), Description("读取安全锁定状态。")]
    public static Task<CallToolResult> GetSafetyLockState(Session s) => Tool.Run(s, nameof(GetSafetyLockState), async p =>
    {
        await RequireSafety(s);
        return new { locked = await p!.IsSafetyLockedAsync() };
    });

    [McpServerTool(Name = "SafetyLock"), Description("安全锁定 GuardLogix 项目，口令可从进程环境变量读取。")]
    public static Task<CallToolResult> SafetyLock(Session s, string? passwordEnv = null) =>
        ChangeLock(s, nameof(SafetyLock), true, passwordEnv);

    [McpServerTool(Name = "SafetyUnlock"), Description("解除 GuardLogix 安全锁定，口令可从进程环境变量读取。")]
    public static Task<CallToolResult> SafetyUnlock(Session s, string? passwordEnv = null) =>
        ChangeLock(s, nameof(SafetyUnlock), false, passwordEnv);

    private static Task<CallToolResult> ChangeLock(Session s, string operation, bool locked, string? passwordEnv) =>
        Tool.Run(s, operation, async p =>
        {
            await RequireSafety(s);
            var pass = Password(passwordEnv);
            try
            {
                if (locked) await p!.SafetyLockAsync(pass); else await p!.SafetyUnlockAsync(pass);
                s.MarkChanged("safety", null, null, locked ? "lock" : "unlock");
                return new { locked = await p!.IsSafetyLockedAsync() };
            }
            catch (Exception e) when (pass.Length > 0)
            {
                s.Events.Take();
                throw SafeError(e, pass);
            }
        });

    [McpServerTool(Name = "SetSafetyPassword"), Description("设置或清除安全锁定或解锁口令。kind 传 lock/unlock，口令从服务器环境变量读取。清除用 clear=true。")]
    public static Task<CallToolResult> SetSafetyPassword(Session s, string kind, string? newPasswordEnv = null,
        string? oldPasswordEnv = null, bool clear = false) =>
        Tool.Run(s, nameof(SetSafetyPassword), async p =>
        {
            if (kind is not ("lock" or "unlock")) throw new UserError("kind 只能是 lock 或 unlock");
            if (clear == !string.IsNullOrWhiteSpace(newPasswordEnv)) throw new UserError("必须指定 newPasswordEnv 或 clear=true");
            await RequireSafety(s);
            var updated = clear ? "" : Password(newPasswordEnv);
            var old = Password(oldPasswordEnv);
            try
            {
                if (kind == "lock") await p!.SetSafetyLockPasswordAsync(updated, old);
                else await p!.SetSafetyUnlockPasswordAsync(updated, old);
            }
            catch (Exception e)
            {
                s.Events.Take();
                throw SafeError(e, updated, old);
            }
            s.MarkChanged("safety", null, null, $"set {kind} password");
            return new { kind, updated = true, cleared = clear };
        });

    [McpServerTool(Name = "GetSafetyNetworkNumber", ReadOnly = true), Description("从 GuardLogix SDK 读取指定模块的安全网络号 SNN。")]
    public static Task<CallToolResult> GetSafetyNetworkNumber(Session s, string module = "Local") =>
        Tool.Run(s, nameof(GetSafetyNetworkNumber), async p =>
        {
            var model = await RequireSafety(s);
            var actual = model.Modules.FirstOrDefault(m => ProjectModel.Cmp.Equals(m.Name, module))
                ?? throw new UserError($"没有模块 {module}");
            return new { module = actual.Name, snn = await p!.GetSafetyNetworkNumberAsync(actual.Name) };
        });

    [McpServerTool(Name = "CreateSafetyProgram"), Description("在 GuardLogix 安全任务内新建安全程序、RLL 主例程和可选 BOOL 安全标签。已有安全任务时自动沿用。")]
    public static Task<CallToolResult> CreateSafetyProgram(Session s, string name, string? tags = null,
        string task = "SafetyTask", int periodMs = 20, int priority = 10) =>
        Tool.Run(s, nameof(CreateSafetyProgram), async _ =>
        {
            Ops.RequireName(name, "安全程序");
            Ops.RequireName(task, "安全任务");
            if (periodMs is < 1 or > 500 || priority is < 1 or > 15)
                throw new UserError("安全任务周期须在 1..500 ms，优先级在 1..15");
            var model = await RequireSafety(s);
            if (model.FindProgram(name) is not null) throw new UserError($"程序 {name} 已存在");
            var names = tags is null ? [] : J.Parse<string[]>(tags, "安全标签数组");
            foreach (var tag in names) Ops.RequireName(tag, "安全标签");
            if (names.Distinct(ProjectModel.Cmp).Count() != names.Length) throw new UserError("安全标签重名");
            var old = SafetyTasks(model).SingleOrDefault();
            if (old is null && model.Tasks.Any(t => ProjectModel.Cmp.Equals(t.Name, task))) throw new UserError($"任务 {task} 已存在");
            var taskElement = old is not null ? new XElement(old) : new XElement("Task", new XAttribute("Name", task),
                new XAttribute("Class", "Safety"), new XAttribute("Type", "PERIODIC"), new XAttribute("Rate", periodMs),
                new XAttribute("Priority", priority), new XAttribute("Watchdog", periodMs));
            taskElement.SetAttributeValue("Use", "Target");
            var scheduled = taskElement.Element("ScheduledPrograms");
            if (scheduled is null) { scheduled = new XElement("ScheduledPrograms"); taskElement.Add(scheduled); }
            scheduled.Add(new XElement("ScheduledProgram", new XAttribute("Name", name)));
            var program = new XElement("Program", new XAttribute("Use", "Target"), new XAttribute("Class", "Safety"),
                new XAttribute("Name", name), new XAttribute("MainRoutineName", "MainRoutine"),
                new XElement("Tags", names.Select(tag => new XElement("Tag", new XAttribute("Name", tag),
                    new XAttribute("Class", "Safety"), new XAttribute("TagType", "Base"), new XAttribute("DataType", "BOOL"),
                    new XAttribute("Radix", "Decimal"), new XAttribute("ExternalAccess", "Read Only")))),
                new XElement("Routines", new XElement("Routine", new XAttribute("Name", "MainRoutine"), new XAttribute("Type", "RLL"),
                    new XElement("RLLContent", new XElement("Rung", new XAttribute("Number", 0), new XAttribute("Type", "N"),
                        L5xBuilder.Cdata("Text", "NOP();"))))));
            var builder = await Ops.Builder(s);
            var import = await Ops.ImportFragment(s, builder.Doc("Controller", new[]
                { L5xBuilder.Ctx("Programs", program), L5xBuilder.Ctx("Tasks", taskElement) }), "safety_program");
            s.MarkChanged("safety", name, null, "create safety program");
            var actual = await s.ModelAsync();
            var taskName = (string?)taskElement.Attribute("Name");
            var placed = SafetyTasks(actual).SingleOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), taskName));
            var programXml = actual.Doc.Root!.Elements("Controller").Elements("Programs").Elements("Program")
                .SingleOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));
            if (placed?.Elements("ScheduledPrograms").Elements("ScheduledProgram")
                    .Any(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)) != true ||
                (string?)programXml?.Attribute("Class") != "Safety" ||
                names.Any(n => !programXml.Elements("Tags").Elements("Tag").Any(t =>
                    ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), n) && (string?)t.Attribute("DataType") == "BOOL" &&
                    ((string?)t.Attribute("Class") is null or "Safety"))))
                throw new UserError("安全程序、标签或调度未完整回读");
            return new { task = taskName, program = name, tags = names, import };
        });

    private static async Task<ProjectModel> RequireSafety(Session s)
    {
        var m = await s.ModelAsync();
        if (!SafetyTasks(m).Any() && m.Doc.Root?.Element("Controller")?.Element("SafetyInfo") is null)
            throw new UserError($"当前控制器 {m.ProcessorType} 不是可识别的 GuardLogix 安全工程");
        return m;
    }

    private static IEnumerable<XElement> SafetyTasks(ProjectModel m) =>
        m.Doc.Root!.Elements("Controller").Elements("Tasks").Elements("Task")
            .Where(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Class"), "Safety"));

    private static async Task<string?> ReadSignature(LogixProject project)
    {
        try
        {
            var value = await project.GetSafetySignatureAsync();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (OperationFailedException e) when (Tool.SdkCode(e.Message) == "XMLSrv_E_NO_VALUE_TO_GET")
        {
            return null;
        }
    }

    private static string Password(string? variable) => variable is null ? "" :
        Environment.GetEnvironmentVariable(variable) ?? throw new UserError("指定的口令环境变量未设置");

    private static UserError SafeError(Exception e, params string[] secrets)
    {
        var msg = e.GetType().Name + ": " + e.Message;
        foreach (var secret in secrets.Where(s => s.Length > 0)) msg = msg.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        return new UserError(msg);
    }
}
