using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class ProgramParamTools
{
    static bool IsProgramParam(TagDef t) =>
        t.Usage is not null && L5xBuilder.ValidProgramParamUsages.Contains(t.Usage);

    [McpServerTool(Name = "ListProgramParameters", ReadOnly = true), Description("列出指定程序的 Program Parameters（Input / Output / InOut / Public）。")]
    public static Task<CallToolResult> ListProgramParameters(Session s, [Description("程序名")] string program) => Tool.Run(s, nameof(ListProgramParameters), async _ =>
    {
        var m = await s.ModelAsync();
        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
        var list = prog.Tags.Where(IsProgramParam).Select(t => new
        {
            t.Name, t.DataType, t.Usage, t.Dimensions, t.Radix, t.Constant, t.ExternalAccess, t.Description,
        }).ToList();
        return new { program = prog.Name, count = list.Count, parameters = list };
    });

    [McpServerTool(Name = "CreateProgramParameters"), Description("""
        在程序里批量新建 Program Parameters（Input / Output / InOut / Public）。
        parameters 是 JSON 数组：[{"name":"InSpeed","dataType":"REAL","usage":"Input","description":"速度给定"},{"name":"OutRun","dataType":"BOOL","usage":"Output"}]。
        可选 dimensions、radix、constant、externalAccess。
        """)]
    public static Task<CallToolResult> CreateProgramParameters(Session s,
        [Description("程序名")] string program,
        [Description("参数 JSON 数组")] string parameters,
        [Description("同名时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(CreateProgramParameters), async _ =>
    {
        var specs = J.Parse<List<ProgramParamSpec>>(parameters, "parameters");
        if (specs.Count == 0) throw new UserError("parameters 为空");
        var m = await s.ModelAsync();
        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");

        var dup = specs.GroupBy(x => x.Name, ProjectModel.Cmp).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) throw new UserError($"parameters 里重名：{string.Join(", ", dup)}");

        var existing = new List<string>();
        foreach (var sp in specs)
        {
            Ops.RequireName(sp.Name, "参数名");
            if (string.IsNullOrWhiteSpace(sp.Usage) || !L5xBuilder.ValidProgramParamUsages.Contains(sp.Usage.Trim()))
                throw new UserError($"参数 {sp.Name} 的 usage「{sp.Usage}」非法，允许：Input / Output / InOut / Public");
            if (string.IsNullOrWhiteSpace(sp.DataType)) throw new UserError($"参数 {sp.Name} 缺 dataType");
            if (!IsKnownType(m, sp.DataType)) throw new UserError($"参数 {sp.Name} 的数据类型 {sp.DataType} 在工程里不存在");
            L5xBuilder.NormalizeExternalAccess(sp.ExternalAccess);
            L5xBuilder.NormalizeRadix(sp.Radix);
            if (prog.Tags.Any(t => ProjectModel.Cmp.Equals(t.Name, sp.Name))) existing.Add(sp.Name);
        }
        if (existing.Count > 0 && !overwrite)
            throw new UserError($"程序 {program} 已存在同名标签/参数：{string.Join(", ", existing)}（overwrite=true 覆盖）");

        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.ProgramParameters(prog.Name, specs), "progparams");
        s.MarkChanged("programParameters", prog.Name, null, string.Join(",", specs.Select(x => x.Name)));

        var m2 = await s.ModelAsync();
        var p2 = m2.FindProgram(prog.Name)!;
        var created = specs.Select(sp => p2.Tags.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, sp.Name)))
            .Where(t => t is not null)
            .Select(t => new { t!.Name, t.DataType, t.Usage, t.Dimensions }).ToList();
        if (created.Count != specs.Count) throw new UserError("部分程序参数导入后回读找不到");
        return new { program = prog.Name, count = created.Count, parameters = created, r };
    });

    [McpServerTool(Name = "DeleteProgramParameters"), Description("删除程序的 Program Parameters。默认先检查 ParameterConnections 与逻辑引用，有引用拒绝，force=true 强删。")]
    public static Task<CallToolResult> DeleteProgramParameters(Session s,
        [Description("程序名")] string program,
        [Description("参数名 JSON 数组")] string names,
        [Description("忽略引用强删")] bool force = false) => Tool.Run(s, nameof(DeleteProgramParameters), async _ =>
    {
        var list = J.Parse<List<string>>(names, "names");
        if (list.Count == 0) throw new UserError("names 为空");
        var m = await s.ModelAsync();
        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
        var conns = ReadConnections(m);
        var blockers = new List<object>();

        foreach (var n in list)
        {
            var t = prog.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, n))
                ?? throw new UserError($"程序 {program} 中找不到参数 {n}");
            if (!IsProgramParam(t)) throw new UserError($"{program}/{n} 是普通局部标签（Usage={t.Usage ?? "Local"}），请用 DeleteComponents");
            var ep = $"\\{prog.Name}.{t.Name}";
            var hitConns = conns.Where(c => c.ep1.Equals(ep, StringComparison.OrdinalIgnoreCase) || c.ep2.Equals(ep, StringComparison.OrdinalIgnoreCase))
                .Select(c => $"{c.ep1} <-> {c.ep2}").ToList();
            if (hitConns.Count > 0) blockers.Add(new { name = t.Name, parameterConnections = hitConns });
            var uses = CrossReference.FindTagUsages(m, t.Name, prog.Name);
            if (uses.Count > 0) blockers.Add(new { name = t.Name, usedInLogic = uses.Take(10), total = uses.Count });
        }
        if (blockers.Count > 0 && !force)
            throw new UserError("程序参数仍有连接或逻辑引用，未删除（force=true 强删）：" + J.S(blockers));

        var b = await Ops.Builder(s);
        var delSpecs = list.Select(n => new DeleteSpec("tag", n, prog.Name));
        var r = await Ops.ImportFragment(s, b.Delete(delSpecs), "delparam");
        s.MarkChanged("deleteProgramParameters", prog.Name, null, string.Join(",", list));
        return new { program = prog.Name, deleted = list, r };
    });

    [McpServerTool(Name = "ListParameterConnections", ReadOnly = true), Description("列出控制器里所有程序参数连接（ParameterConnections），可按程序名过滤。")]
    public static Task<CallToolResult> ListParameterConnections(Session s, [Description("可选：按程序名过滤")] string? program = null) =>
        Tool.Run(s, nameof(ListParameterConnections), async _ =>
        {
            var m = await s.ModelAsync();
            var list = ReadConnections(m);
            if (!string.IsNullOrWhiteSpace(program))
            {
                var pre = "\\" + program.Trim() + ".";
                list = list.Where(c => c.ep1.StartsWith(pre, StringComparison.OrdinalIgnoreCase) || c.ep2.StartsWith(pre, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return new { count = list.Count, connections = list.Select(c => new { endPoint1 = c.ep1, endPoint2 = c.ep2 }) };
        });

    [McpServerTool(Name = "CreateParameterConnection"), Description("""
        新建程序参数连接（ParameterConnection）。
        endPoint1 / endPoint2 格式："\ProgramA.ParamOut" 或 "ProgramA.ParamOut"（自动规范化为 \ProgramA.ParamOut），也支持控制器标签名（如 "CtrlTag"）。
        会预检两端存在性且程序端必须是 Input/Output/InOut/Public 参数。
        """)]
    public static Task<CallToolResult> CreateParameterConnection(Session s,
        [Description("端点 1，如 \\ProgA.OutVal 或 ProgA.OutVal")] string endPoint1,
        [Description("端点 2，如 \\ProgB.InVal 或 CtrlTag")] string endPoint2) => Tool.Run(s, nameof(CreateParameterConnection), async _ =>
    {
        var m = await s.ModelAsync();
        var ep1 = NormalizeAndValidateEndpoint(m, endPoint1, "endPoint1");
        var ep2 = NormalizeAndValidateEndpoint(m, endPoint2, "endPoint2");
        if (ep1.Equals(ep2, StringComparison.OrdinalIgnoreCase))
            throw new UserError($"不能把参数 {ep1} 连接到自己");
        var existing = ReadConnections(m);
        if (existing.Any(c => (c.ep1.Equals(ep1, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(ep2, StringComparison.OrdinalIgnoreCase))
            || (c.ep1.Equals(ep2, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(ep1, StringComparison.OrdinalIgnoreCase))))
            return new { alreadyExists = true, endPoint1 = ep1, endPoint2 = ep2 };

        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.ParameterConnection(ep1, ep2, "Target"), "pconn");
        s.MarkChanged("parameterConnection", null, null, $"{ep1}<->{ep2}");

        var conns2 = ReadConnections(await s.ModelAsync());
        if (!conns2.Any(c => (c.ep1.Equals(ep1, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(ep2, StringComparison.OrdinalIgnoreCase))
            || (c.ep1.Equals(ep2, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(ep1, StringComparison.OrdinalIgnoreCase))))
            throw new UserError($"导入报成功但回读找不到参数连接 {ep1} <-> {ep2}");
        return new { created = true, endPoint1 = ep1, endPoint2 = ep2, r };
    });

    [McpServerTool(Name = "DeleteParameterConnection"), Description("删除指定的程序参数连接（ParameterConnection）。因 SDK 局部导入不支持删除无 Name 的 ParameterConnection，本工具走「整工程导出 L5X → 移除该节点 → 重载写回原 ACD → 回读确认」。")]
    public static Task<CallToolResult> DeleteParameterConnection(Session s,
        [Description("端点 1")] string endPoint1,
        [Description("端点 2")] string endPoint2) => Tool.Run(s, nameof(DeleteParameterConnection), async _ =>
    {
        var m = await s.ModelAsync();
        var conns = ReadConnections(m);
        string n1 = NormalizeEndpointSyntax(m, endPoint1), n2 = NormalizeEndpointSyntax(m, endPoint2);
        var hit = conns.FirstOrDefault(c =>
            (c.ep1.Equals(n1, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(n2, StringComparison.OrdinalIgnoreCase))
            || (c.ep1.Equals(n2, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(n1, StringComparison.OrdinalIgnoreCase)));
        if (hit == default) throw new UserError($"找不到参数连接 {n1} <-> {n2}");

        var fullL5x = await s.ExportFullAsync();
        var doc = XDocument.Load(fullL5x, LoadOptions.PreserveWhitespace);
        var pcs = doc.Root!.Element("Controller")?.Element("ParameterConnections");
        var targets = pcs?.Elements("ParameterConnection").Where(e =>
        {
            var e1 = (string?)e.Attribute("EndPoint1") ?? "";
            var e2 = (string?)e.Attribute("EndPoint2") ?? "";
            return (e1.Equals(hit.ep1, StringComparison.OrdinalIgnoreCase) && e2.Equals(hit.ep2, StringComparison.OrdinalIgnoreCase))
                || (e1.Equals(hit.ep2, StringComparison.OrdinalIgnoreCase) && e2.Equals(hit.ep1, StringComparison.OrdinalIgnoreCase));
        }).ToList() ?? [];
        if (targets.Count == 0) throw new UserError($"整工程 L5X 中找不到参数连接 {hit.ep1} <-> {hit.ep2}");
        foreach (var t in targets) t.Remove();
        if (pcs is not null && !pcs.HasElements) pcs.Remove();
        L5xBuilder.Save(doc, fullL5x);

        await s.ReloadFromL5xAsync(fullL5x);
        s.MarkChanged("deleteParameterConnection", null, null, $"{hit.ep1}<->{hit.ep2}");

        var conns2 = ReadConnections(await s.ModelAsync());
        if (conns2.Any(c => (c.ep1.Equals(hit.ep1, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(hit.ep2, StringComparison.OrdinalIgnoreCase))
            || (c.ep1.Equals(hit.ep2, StringComparison.OrdinalIgnoreCase) && c.ep2.Equals(hit.ep1, StringComparison.OrdinalIgnoreCase))))
            throw new UserError($"重载后参数连接 {hit.ep1} <-> {hit.ep2} 仍在");
        return new { deleted = true, endPoint1 = hit.ep1, endPoint2 = hit.ep2, remainingCount = conns2.Count };
    });

    static List<(string ep1, string ep2)> ReadConnections(ProjectModel m) =>
        m.Doc.Root!.Element("Controller")?.Element("ParameterConnections")?.Elements("ParameterConnection")
            .Select(e => ((string?)e.Attribute("EndPoint1") ?? "", (string?)e.Attribute("EndPoint2") ?? ""))
            .Where(x => x.Item1.Length > 0 && x.Item2.Length > 0)
            .ToList() ?? [];

    static string NormalizeEndpointSyntax(ProjectModel m, string raw)
    {
        var t = raw.Trim();
        if (t.StartsWith('\\')) return t;
        var dot = t.IndexOf('.');
        if (dot > 0 && m.FindProgram(t[..dot]) is { } p) return $"\\{p.Name}{t[dot..]}";
        return t;
    }

    static string NormalizeAndValidateEndpoint(ProjectModel m, string raw, string field)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new UserError($"{field} 不能为空");
        var t = NormalizeEndpointSyntax(m, raw);
        if (t.StartsWith('\\'))
        {
            var body = t[1..];
            var dot = body.IndexOf('.');
            if (dot <= 0 || dot == body.Length - 1) throw new UserError($"{field}「{raw}」格式非法，应为 \\ProgramName.ParamName");
            var progName = body[..dot];
            var paramPath = body[(dot + 1)..];
            var paramBase = paramPath.Split('.', '[')[0];
            var prog = m.FindProgram(progName) ?? throw new UserError($"{field} 引用的程序 {progName} 不存在");
            var tag = prog.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, paramBase))
                ?? throw new UserError($"{field} 引用的参数 {prog.Name}.{paramBase} 不存在");
            if (!IsProgramParam(tag))
                throw new UserError($"{field}「{prog.Name}.{tag.Name}」不是 Program Parameter（当前 Usage={tag.Usage ?? "Local"}），不能建立 ParameterConnection");
            return $"\\{prog.Name}.{tag.Name}{paramPath[paramBase.Length..]}";
        }
        // 控制器标签端点
        var err = CrossReference.ValidateAliasTarget(m, t, null);
        if (err is not null) throw new UserError($"{field}「{raw}」校验失败：{err}");
        return t;
    }

    static bool IsKnownType(ProjectModel m, string type) =>
        L5xBuilder.Scalars.Contains(type) || type.Equals("STRING", StringComparison.OrdinalIgnoreCase)
        || m.FindDataType(type) is not null || m.FindAoi(type) is not null
        || m.Doc.Descendants("DataType").Any(d => ProjectModel.Cmp.Equals((string?)d.Attribute("Name"), type));
}
