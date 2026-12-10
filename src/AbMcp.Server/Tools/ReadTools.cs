using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class ReadTools
{
    [McpServerTool(Name = "GetProjectOverview", ReadOnly = true), Description("工程总览：控制器、任务→程序→例程（类型/梯级数/ST 行数）、标签/UDT/AOI/模块数量、未保存状态。")]
    public static Task<CallToolResult> GetProjectOverview(Session s) => Tool.Run(s, nameof(GetProjectOverview), async _ =>
    {
        var m = await s.ModelAsync();
        var scheduled = m.Tasks.SelectMany(t => t.ScheduledPrograms).ToHashSet(ProjectModel.Cmp);
        return new
        {
            path = s.ProjectPath, dirty = s.Dirty,
            controller = new { name = m.ControllerName, processor = m.ProcessorType, revision = m.SoftwareRevision },
            tasks = m.Tasks.Select(t => new { t.Name, t.Type, t.Rate, t.Priority, t.Watchdog, t.InhibitTask, t.DisableUpdateOutputs, t.EventTrigger, t.EventTag, t.EnableTimeout, t.Description, programs = t.ScheduledPrograms }),
            programs = m.Programs.Select(p => new
            {
                p.Name, p.MainRoutine, p.FaultRoutine, p.Disabled, p.UseAsFolder, p.Parent, p.Description, scheduled = scheduled.Contains(p.Name), tags = p.Tags.Count,
                routines = p.Routines.Select(r => new { r.Name, r.Type, rungs = r.Type == "RLL" ? r.Rungs.Count : (int?)null, lines = r.Type == "ST" ? r.Lines.Count : (int?)null }),
            }),
            counts = new { controllerTags = m.ControllerTags.Count, dataTypes = m.DataTypes.Count, aois = m.Aois.Count, modules = m.Modules.Count },
            dataTypes = m.DataTypes.Select(d => d.Name),
            aois = m.Aois.Select(a => a.Name),
            changesThisSession = s.Changes.Count,
        };
    });

    [McpServerTool(Name = "ListTags", ReadOnly = true), Description("列标签。scope：controller（默认）/ 程序名 / all。filter 按名字子串或通配（*、?），dataType 精确过滤。")]
    public static Task<CallToolResult> ListTags(Session s,
        [Description("controller / 程序名 / all")] string scope = "controller",
        [Description("名字过滤，支持 * ? 通配，可空")] string? filter = null,
        [Description("数据类型过滤，可空")] string? dataType = null,
        [Description("最多返回条数")] int limit = 500) => Tool.Run(s, nameof(ListTags), async _ =>
    {
        var m = await s.ModelAsync();
        IEnumerable<TagDef> tags = scope.Equals("controller", StringComparison.OrdinalIgnoreCase) ? m.ControllerTags
            : scope.Equals("all", StringComparison.OrdinalIgnoreCase) ? m.ControllerTags.Concat(m.Programs.SelectMany(p => p.Tags))
            : (m.FindProgram(scope) ?? throw new UserError($"没有程序 {scope}")).Tags;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var rx = filter.Contains('*') || filter.Contains('?')
                ? new Regex("^" + Regex.Escape(filter).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase)
                : new Regex(Regex.Escape(filter), RegexOptions.IgnoreCase);
            tags = tags.Where(t => rx.IsMatch(t.Name));
        }
        if (!string.IsNullOrWhiteSpace(dataType)) tags = tags.Where(t => t.DataType.Equals(dataType, StringComparison.OrdinalIgnoreCase));
        var list = tags.ToList();
        return new
        {
            total = list.Count, truncated = list.Count > limit,
            tags = list.Take(limit).Select(t => new { t.Name, t.DataType, t.Dimensions, t.TagType, t.AliasFor, t.Scope, t.Description, t.Constant }),
        };
    });

    [McpServerTool(Name = "GetTag", ReadOnly = true), Description("读一个标签的定义和离线值（结构体/数组按成员展开）。program 给程序名表示程序标签，空=按作用域先找控制器标签。AOI 实例只展开参数；AOI 本地标签的初值在定义里，用 GetAois 看 localTags 的 defaultData。")]
    public static Task<CallToolResult> GetTag(Session s, [Description("标签名")] string name, [Description("程序名，可空")] string? program = null) => Tool.Run(s, nameof(GetTag), async _ =>
    {
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(name) : m.ResolveTag(program, name)) ?? throw new UserError($"找不到标签 {name}" + (program is null ? "（控制器作用域）" : $"（程序 {program} 及控制器作用域）"));
        var el = FindTagElement(m, t);
        var prod = el?.Element("ProduceInfo");
        var cons = el?.Element("ConsumeInfo");
        var comments = el?.Element("Comments")?.Elements("Comment")
            .Where(c => c.Attribute("Operand") is not null)
            .ToDictionary(c => (string)c.Attribute("Operand")!, c => c.Value.Trim());
        return new
        {
            t.Name, t.DataType, t.Dimensions, t.TagType, t.AliasFor, t.Scope, t.Description, t.Constant, t.Radix, t.ExternalAccess,
            produceInfo = prod is null ? null : prod.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
            consumeInfo = cons is null ? null : cons.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
            comments = comments is { Count: > 0 } ? comments : null,
            value = el is null ? null : DecodeData(el),
        };
    });

    static XElement? FindTagElement(ProjectModel m, TagDef t)
    {
        var c = m.Doc.Root!.Element("Controller")!;
        var parent = t.Scope == "Controller" ? c.Element("Tags")
            : c.Element("Programs")?.Elements("Program").FirstOrDefault(p => ProjectModel.Cmp.Equals((string?)p.Attribute("Name"), t.Scope["Program:".Length..]))?.Element("Tags");
        return parent?.Elements("Tag").FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), t.Name));
    }

    /// <summary>把 L5X 的 Decorated 数据转成 JSON 友好的树。</summary>
    public static object? DecodeData(XElement tag)
    {
        var dec = tag.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Decorated");
        if (dec is null)
        {
            var str = tag.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "String");
            return str?.Value;
        }
        var first = dec.Elements().FirstOrDefault();
        return first is null ? null : Node(first);
    }

    static object? Node(XElement e) => e.Name.LocalName switch
    {
        "DataValue" => (string?)e.Attribute("Value"),
        "DataValueMember" => (string?)e.Attribute("Value") ?? (object?)e.Value,
        "Array" or "ArrayMember" => e.Elements("Element").Select(x => x.Elements().FirstOrDefault() is { } c ? Node(c) : (object?)(string?)x.Attribute("Value")).ToList(),
        "Structure" or "StructureMember" => e.Elements().Where(x => x.Attribute("Name") is not null)
            .ToDictionary(x => (string)x.Attribute("Name")!, Node),
        _ => e.Value,
    };

    [McpServerTool(Name = "ReadRoutine", ReadOnly = true), Description("读例程内容：RLL 梯级、ST 代码行、FBD 图页、SFC 节点及嵌入 ST。from/count 按顶层条目分页。直接从工程导出。")]
    public static Task<CallToolResult> ReadRoutine(Session s,
        [Description("程序名")] string program, [Description("例程名")] string routine,
        [Description("起始梯级号/行号")] int from = 0, [Description("最多条数")] int count = 200) => Tool.Run(s, nameof(ReadRoutine), async p =>
    {
        var file = s.NewWorkFile("rtn");
        await p!.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, routine), file);
        var r = Ops.PickRoutine(XDocument.Load(file), routine);
        var type = (string?)r.Attribute("Type") ?? "";
        object content;
        object? graphSettings = null;
        int total;
        if (type == "RLL")
        {
            var rungs = r.Descendants("Rung").ToList();
            total = rungs.Count;
            content = rungs.Skip(from).Take(count).Select(g => new
            {
                n = int.TryParse((string?)g.Attribute("Number"), out var n) ? n : -1,
                text = g.Element("Text")?.Value.Trim(),
                comment = g.Element("Comment")?.Value.Trim(),
            }).ToList();
        }
        else if (type == "ST")
        {
            var lines = r.Descendants("Line").ToList();
            total = lines.Count;
            content = lines.Skip(from).Take(count).Select(l => new { n = int.TryParse((string?)l.Attribute("Number"), out var n) ? n : -1, text = l.Value }).ToList();
        }
        else if (type is "FBD" or "SFC")
        {
            var graphs = r.Elements(type + "Content").ToArray();
            var elements = graphs.SelectMany(graph => graph.Elements()).ToArray();
            total = elements.Length;
            content = elements.Skip(from).Take(count).Select(GraphRoutineTools.ReadElement).ToArray();
            graphSettings = graphs.Select(graph => graph.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value)).ToArray();
        }
        else { total = 0; content = $"{type} 例程只提供原始 L5X：{file}"; }
        return new { program, routine, type, total, from, content, graphSettings, description = r.Element("Description")?.Value.Trim() };
    });

    [McpServerTool(Name = "GetDataTypes", ReadOnly = true), Description("列用户数据类型（UDT），或给 name 看某个 UDT 的成员。")]
    public static Task<CallToolResult> GetDataTypes(Session s, [Description("UDT 名，空=列全部")] string? name = null) => Tool.Run(s, nameof(GetDataTypes), async _ =>
    {
        var m = await s.ModelAsync();
        if (name is null) return m.DataTypes.Select(d => new { d.Name, d.Family, d.Description, members = d.Members.Count(x => !x.Hidden) });
        var dt = m.FindDataType(name) ?? throw new UserError($"没有 UDT {name}");
        return new { dt.Name, dt.Family, dt.Description, members = dt.Members.Where(x => !x.Hidden).Select(x => new { x.Name, DataType = x.DataType == "BIT" ? "BOOL" : x.DataType, x.Dimension, x.ExternalAccess, x.Description }) };
    });

    [McpServerTool(Name = "GetAois", ReadOnly = true), Description("列 AOI，或给 name 看某个 AOI 的参数、本地标签和内部例程。")]
    public static Task<CallToolResult> GetAois(Session s, [Description("AOI 名，空=列全部")] string? name = null) => Tool.Run(s, nameof(GetAois), async _ =>
    {
        var m = await s.ModelAsync();
        var language = AoiBuilder.DocumentLanguage(m);
        if (name is null) return AoiBuilder.Definitions(m).Select(a => new
        {
            name = (string?)a.Attribute("Name"), revision = (string?)a.Attribute("Revision"),
            description = AoiBuilder.ReadDocumentText(a.Element("Description"), language),
            @protected = a.Name == "EncodedData" || a.Attribute("EncodedType") is not null || a.Descendants("EncodedData").Any(),
            signed = a.Attributes().Any(x => x.Name.LocalName.EndsWith("SignatureID", StringComparison.OrdinalIgnoreCase) && x.Value is not ("" or "0")),
            parameters = a.Elements("Parameters").Elements("Parameter").Count(), routines = a.Elements("Routines").Elements("Routine").Count()
        }).ToList();
        return AoiTools.Describe(AoiBuilder.Definition(m, name), language);
    });

    [McpServerTool(Name = "ListModules", ReadOnly = true), Description("列 I/O 模块树：名字、目录号、父模块、地址（槽号/IP）、是否禁用。")]
    public static Task<CallToolResult> ListModules(Session s) => Tool.Run(s, nameof(ListModules), async _ =>
    {
        var m = await s.ModelAsync();
        return m.Modules.Select(x => new { x.Name, x.CatalogNumber, x.ParentModule, x.Address, x.Inhibited, ioTags = x.ConnectionTagSuffixes });
    });

    [McpServerTool(Name = "SearchLogic", ReadOnly = true), Description("在全部梯级和 ST 行里搜文本（默认子串，不分大小写；regex=true 用正则）。")]
    public static Task<CallToolResult> SearchLogic(Session s, [Description("要搜的文本或正则")] string pattern, bool regex = false, int limit = 200) => Tool.Run(s, nameof(SearchLogic), async _ =>
    {
        var m = await s.ModelAsync();
        var rx = new Regex(regex ? pattern : Regex.Escape(pattern), RegexOptions.IgnoreCase);
        var hits = new List<object>();
        IEnumerable<(string container, RoutineDef r)> All() =>
            m.Programs.SelectMany(p => p.Routines.Select(r => ("Program:" + p.Name, r)))
             .Concat(m.Aois.SelectMany(a => a.Routines.Select(r => ("AOI:" + a.Name, r))));
        foreach (var (container, r) in All())
        {
            foreach (var g in r.Rungs) if (rx.IsMatch(g.Text) || (g.Comment is not null && rx.IsMatch(g.Comment))) hits.Add(new { container, routine = r.Name, rung = g.Number, text = g.Text });
            foreach (var l in r.Lines) if (rx.IsMatch(l.Text)) hits.Add(new { container, routine = r.Name, line = l.Number, text = l.Text });
        }
        return new { total = hits.Count, hits = hits.Take(limit) };
    });

    [McpServerTool(Name = "FindTagUsages", ReadOnly = true), Description("定位标签引用及读写方向。RLL 返回梯级号，ST 返回行号，FBD/SFC 返回图元 ID 并附适用的 Sheet 或嵌入 ST 行号。program 为空查控制器标签，否则查程序标签。")]
    public static Task<CallToolResult> FindTagUsages(Session s, [Description("标签名（不带成员）")] string tag, [Description("程序名，可空")] string? program = null) => Tool.Run(s, nameof(FindTagUsages), async _ =>
    {
        var m = await s.ModelAsync();
        var usages = CrossReference.FindTagUsages(m, tag, program);
        return new { tag, program, total = usages.Count, usages };
    });

    [McpServerTool(Name = "ExportComponent", ReadOnly = true), Description("把工程里某个对象导出成 L5X 文件（原样，可给别的工程导入）。xpath 例：Controller/Tags/Tag[@Name='X']、Controller/Programs/Program[@Name='P']、Controller/DataTypes/DataType[@Name='U']、Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name='A']。")]
    public static Task<CallToolResult> ExportComponent(Session s, [Description("对象 XPath")] string xpath, [Description("输出 .L5X 绝对路径（不能已存在）")] string outPath) => Tool.Run(s, nameof(ExportComponent), async p =>
    {
        if (File.Exists(outPath)) throw new UserError($"已存在：{outPath}");
        await p!.PartialExportToXmlFileAsync(xpath, outPath);
        return new { exported = outPath, bytes = new FileInfo(outPath).Length };
    });
}
