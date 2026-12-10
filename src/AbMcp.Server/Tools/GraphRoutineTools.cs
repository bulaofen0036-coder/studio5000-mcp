using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static partial class GraphRoutineTools
{
    [McpServerTool(Name = "WriteFbdRoutine"), Description("""
        新建或整体替换 FBD。graph 为 JSON：{"sheets":[{"name":"Logic","nodes":[{"key":"in","kind":"IRef","operand":"Input"},{"key":"add","kind":"Block","type":"ADD","operand":"Add_Instance"}],"wires":[{"from":"in","to":"add","toPin":"SourceA"}]}]}。
        节点支持 IRef/ORef、ICon/OCon（connector）、Block、Function、AddOnInstruction（inOut）。可选 x/y、visiblePins；反馈线用 feedback:true。实例标签须已存在。覆盖须明确 replace=true。
        """)]
    public static Task<CallToolResult> WriteFbdRoutine(Session s, string program, string name, string graph,
        bool replace = false, string? description = null) =>
        WriteGraph(s, nameof(WriteFbdRoutine), program, name, "FBD", replace, description,
            (m, p) => (BuildFbd(J.Parse<FbdSpec>(graph, "FBD graph"), m, p), []));

    [McpServerTool(Name = "WriteSfcRoutine"), Description("""
        新建或整体替换 SFC。graph 为 JSON：{"steps":[{"name":"Step1","initial":true,"actions":[{"name":"Action1","qualifier":"N","st":"Count := Count + 1;"}]}],"transitions":[{"name":"Go","condition":"Ready"}],"stops":[{"name":"Done"}],"links":[{"from":"Step1","to":"Go"},{"from":"Go","to":"Done"}]}。
        branches 支持 Selection/Simultaneous、Diverge/Converge、legs 为名字数组。连接分支主干用分支名，连接腿用腿名。定时动作给 presetMs 或 presetExpression。覆盖须明确 replace=true。
        """)]
    public static Task<CallToolResult> WriteSfcRoutine(Session s, string program, string name, string graph,
        bool replace = false, string? description = null) =>
        WriteGraph(s, nameof(WriteSfcRoutine), program, name, "SFC", replace, description,
            (m, p) => BuildSfc(J.Parse<SfcSpec>(graph, "SFC graph"), m, p));

    private static Task<CallToolResult> WriteGraph(Session s, string tool, string program, string name, string type,
        bool replace, string? description, Func<ProjectModel, ProgramDef, (XElement Content, XElement[] Tags)> build) =>
        Tool.Run(s, tool, async p =>
        {
            Ops.RequireName(name, "例程名");
            var model = await s.ModelAsync();
            var owner = model.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
            var existing = model.FindRoutine(owner.Name, name);
            if (existing is not null && (!replace || existing.Type != type || existing.Protected))
                throw new UserError($"例程 {program}/{name} 已存在。只有同语言的未保护例程可用 replace=true 替换。");
            name = existing?.Name ?? name;
            var (content, tags) = build(model, owner);
            var routine = new XElement("Routine", new XAttribute("Use", "Target"), new XAttribute("Name", name),
                new XAttribute("Type", type), (description ?? existing?.Description) is { } desc
                    ? L5xBuilder.Cdata("Description", desc) : null, content);
            var builder = await Ops.Builder(s);
            var doc = builder.Doc("Controller", L5xBuilder.Ctx("Programs",
                L5xBuilder.Ctx("Program", new XAttribute("Name", owner.Name),
                    tags.Length == 0 ? null : L5xBuilder.Ctx("Tags", tags), L5xBuilder.Ctx("Routines", routine))));
            var import = await Ops.ImportFragment(s, doc, type.ToLowerInvariant(), overwrite: existing is not null);
            s.MarkChanged("routine", owner.Name, name, existing is null ? "create" : "replace");

            var exportPath = s.NewWorkFile("graph_readback");
            await p!.PartialExportToXmlFileAsync(Ops.RoutineXPath(owner.Name, name), exportPath);
            var actual = Ops.PickRoutine(XDocument.Load(exportPath), name).Element(type + "Content")
                ?? throw new UserError($"SDK 导入后未回读到 {type} 图形内容，需检查工程。");
            var expectedCounts = content.Descendants().GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Count());
            if (expectedCounts.Any(pair => actual.Descendants(pair.Key).Count() < pair.Value) ||
                type == "FBD" && actual.Elements("Sheet").Count() != content.Elements("Sheet").Count())
                throw new UserError($"{type} 导入回读的元素数量与请求不符。回读文件 {exportPath}");
            return new { program = owner.Name, name, type, createdTags = tags.Select(t => (string?)t.Attribute("Name")),
                import, exportPath, content = ReadElement(actual) };
        });

    internal static XElement EmptyFbd() => new("FBDContent",
        new XAttribute("SheetSize", "Letter - 8.5 x 11 in"), new XAttribute("SheetOrientation", "Landscape"),
        new XElement("Sheet", new XAttribute("Number", 1)));

    internal static XElement EmptySfc() => new("SFCContent",
        new XAttribute("SheetSize", "Letter - 8.5 x 11 in"), new XAttribute("SheetOrientation", "Landscape"),
        new XAttribute("StepName", "Step"), new XAttribute("TransitionName", "Tran"),
        new XAttribute("ActionName", "Action"), new XAttribute("StopName", "Stop"));

    internal static GraphElement ReadElement(XElement node) => new(node.Name.LocalName,
        node.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
        node.HasElements ? null : node.Value.Length == 0 ? null : node.Value,
        node.Elements().Select(ReadElement).ToArray());

    internal sealed record GraphElement(string Kind, Dictionary<string, string> Attributes, string? Text, GraphElement[] Children);
}
