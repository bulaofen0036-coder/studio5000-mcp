// 整工程 L5X 的只读模型。服务端读类工具和静态检查器共用这一份。
// 约定：名字比较一律不区分大小写（Logix 标识符不区分大小写）。
using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record TagDef(
    string Name,
    string DataType,
    string? Dimensions,      // "4" / "2 3"，标量为 null
    string TagType,          // Base / Alias / Produced / Consumed
    string? AliasFor,
    string? Description,
    string Scope,            // "Controller"、"Program:<名>" 或 "AOI:<名>"
    string? Usage,           // AOI 参数：Input / Output / InOut；AOI 本地标签：Local；其余 null
    string? Radix,
    string? Constant,        // "true"/"false"，没写为 null
    string? ExternalAccess = null)
{
    public bool IsArray => !string.IsNullOrWhiteSpace(Dimensions) && Dimensions!.Trim() != "0";
}

public sealed record RungDef(int Number, string Type, string Text, string? Comment);
public sealed record StLine(int Number, string Text);

public sealed record RoutineDef(
    string Name,
    string Type,             // RLL / ST / FBD / SFC
    IReadOnlyList<RungDef> Rungs,
    IReadOnlyList<StLine> Lines,
    string? Description)
{
    public bool Protected { get; init; }
    internal XElement? Graph { get; init; }
}

public sealed record ProgramDef(
    string Name,
    string? MainRoutine,
    string? FaultRoutine,
    bool Disabled,
    string? Parent,          // 程序文件夹/子程序的上级程序名
    IReadOnlyList<TagDef> Tags,
    IReadOnlyList<RoutineDef> Routines,
    string? Description,
    bool UseAsFolder = false);

public sealed record MemberDef(string Name, string DataType, int Dimension, bool Hidden, string? Description, string? BitTarget, int? BitNumber, string? ExternalAccess = null);

public sealed record DataTypeDef(string Name, string Family, string Class, IReadOnlyList<MemberDef> Members, string? Description);

public sealed record AoiDef(
    string Name,
    string? Revision,
    IReadOnlyList<TagDef> Parameters,
    IReadOnlyList<TagDef> LocalTags,
    IReadOnlyList<RoutineDef> Routines,
    string? Description,
    bool Protected);         // 有源码保护（EncodedData）时为 true，例程看不到

public sealed record ModuleDef(
    string Name,
    string CatalogNumber,
    string? ParentModule,
    string? ParentPortId,
    string? Address,         // 在父端口上的地址：背板槽号或 IP
    bool Inhibited,
    IReadOnlyList<string> ConnectionTagSuffixes, // 该模块生成的 I/O 标签后缀，如 "I"、"O"、"C"
    XElement Element);

public sealed record TaskDef(
    string Name,
    string Type,
    string? Rate,
    string? Priority,
    string? Watchdog,
    IReadOnlyList<string> ScheduledPrograms,
    bool DisableUpdateOutputs = false,
    bool InhibitTask = false,
    string? EventTrigger = null,
    string? EventTag = null,
    bool EnableTimeout = false,
    string? Description = null);

public sealed class ProjectModel
{
    public required XDocument Doc { get; init; }
    public required string ControllerName { get; init; }
    public required string ProcessorType { get; init; }
    public required string SoftwareRevision { get; init; }
    public required string TargetType { get; init; }    // 整工程导出为 Controller
    public required IReadOnlyList<TagDef> ControllerTags { get; init; }
    public required IReadOnlyList<ProgramDef> Programs { get; init; }
    public required IReadOnlyList<DataTypeDef> DataTypes { get; init; }
    public required IReadOnlyList<AoiDef> Aois { get; init; }
    public required IReadOnlyList<ModuleDef> Modules { get; init; }
    public required IReadOnlyList<TaskDef> Tasks { get; init; }

    public static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    public ProgramDef? FindProgram(string name) => Programs.FirstOrDefault(p => Cmp.Equals(p.Name, name));
    public RoutineDef? FindRoutine(string program, string routine) => FindProgram(program)?.Routines.FirstOrDefault(r => Cmp.Equals(r.Name, routine));
    public DataTypeDef? FindDataType(string name) => DataTypes.FirstOrDefault(d => Cmp.Equals(d.Name, name));
    public AoiDef? FindAoi(string name) => Aois.FirstOrDefault(a => Cmp.Equals(a.Name, name));
    public TagDef? FindControllerTag(string name) => ControllerTags.FirstOrDefault(t => Cmp.Equals(t.Name, name));

    /// <summary>按 Logix 作用域规则找标签：先程序标签，再控制器标签。</summary>
    public TagDef? ResolveTag(string? program, string name)
    {
        if (program is not null)
        {
            var hit = FindProgram(program)?.Tags.FirstOrDefault(t => Cmp.Equals(t.Name, name));
            if (hit is not null) return hit;
        }
        return FindControllerTag(name);
    }

    public static ProjectModel Load(string l5xPath) => Load(XDocument.Load(l5xPath, LoadOptions.PreserveWhitespace));

    public static ProjectModel Load(XDocument doc)
    {
        var root = doc.Root ?? throw new InvalidDataException("L5X 没有根元素");
        var c = root.Element("Controller") ?? throw new InvalidDataException("L5X 里没有 Controller 元素");
        var progEls = c.Elements("Programs").Elements("Program").ToList();
        var parentByChild = new Dictionary<string, string>(Cmp);
        foreach (var pe in progEls)
        {
            var pn = A(pe, "Name");
            if (string.IsNullOrEmpty(pn)) continue;
            foreach (var ch in pe.Elements("ChildPrograms").Elements("ChildProgram"))
                if (A(ch, "Name") is { Length: > 0 } cn) parentByChild[cn] = pn;
        }
        return new ProjectModel
        {
            Doc = doc,
            ControllerName = A(c, "Name") ?? "",
            ProcessorType = A(c, "ProcessorType") ?? "",
            SoftwareRevision = A(root, "SoftwareRevision") ?? "",
            TargetType = A(root, "TargetType") ?? "",
            ControllerTags = Tags(c.Element("Tags"), "Controller"),
            Programs = progEls.Select(pe => ParseProgram(pe, parentByChild)).ToList(),
            DataTypes = c.Elements("DataTypes").Elements("DataType").Select(ParseDataType).ToList(),
            Aois = c.Elements("AddOnInstructionDefinitions").Elements().Where(a => a.Name == "AddOnInstructionDefinition" ||
                a.Name == "EncodedData" && A(a, "EncodedType") == "AddOnInstructionDefinition").Select(ParseAoi).ToList(),
            Modules = c.Elements("Modules").Elements("Module").Select(ParseModule).ToList(),
            Tasks = c.Elements("Tasks").Elements("Task").Select(t =>
            {
                var ev = t.Element("EventInfo");
                return new TaskDef(
                    A(t, "Name") ?? "", A(t, "Type") ?? "", A(t, "Rate"), A(t, "Priority"), A(t, "Watchdog"),
                    t.Elements("ScheduledPrograms").Elements("ScheduledProgram").Select(s => A(s, "Name") ?? "").ToList(),
                    string.Equals(A(t, "DisableUpdateOutputs"), "true", StringComparison.OrdinalIgnoreCase),
                    string.Equals(A(t, "InhibitTask"), "true", StringComparison.OrdinalIgnoreCase),
                    ev is null ? null : A(ev, "EventTrigger"),
                    ev is null ? null : A(ev, "EventTag"),
                    ev is not null && string.Equals(A(ev, "EnableTimeout"), "true", StringComparison.OrdinalIgnoreCase),
                    Desc(t));
            }).ToList(),
        };
    }

    internal static string? A(XElement e, string name) => e.Attribute(name)?.Value;
    internal static string? Desc(XElement e) => e.Element("Description")?.Value.Trim();

    static List<TagDef> Tags(XElement? tags, string scope, string? usageOverride = null) =>
        tags?.Elements("Tag").Select(t => ParseTag(t, scope, usageOverride)).ToList() ?? new();

    static TagDef ParseTag(XElement t, string scope, string? usageOverride) => new(
        A(t, "Name") ?? "", A(t, "DataType") ?? "", A(t, "Dimensions"), A(t, "TagType") ?? "Base",
        A(t, "AliasFor"), Desc(t), scope, usageOverride ?? A(t, "Usage"), A(t, "Radix"), A(t, "Constant"), A(t, "ExternalAccess"));

    static RoutineDef ParseRoutine(XElement r) => new(
        A(r, "Name") ?? "", A(r, "Type") ?? "",
        r.Elements("RLLContent").Elements("Rung").Select(g => new RungDef(
            int.TryParse(A(g, "Number"), out var n) ? n : -1, A(g, "Type") ?? "N",
            g.Element("Text")?.Value.Trim() ?? "", g.Element("Comment")?.Value.Trim())).ToList(),
        r.Elements("STContent").Elements("Line").Select(l => new StLine(
            int.TryParse(A(l, "Number"), out var n) ? n : -1, ReadStLine(l))).ToList(),
        Desc(r))
    {
        Protected = r.Element("EncodedData") is not null || A(r, "EncodedType") is not null,
        Graph = r.Element("FBDContent") ?? r.Element("SFCContent"),
    };

    private static string ReadStLine(XElement line)
    {
        var sections = line.Nodes().OfType<XCData>().ToArray();
        return sections.Length == 0 ? line.Value : string.Concat(sections.Select(section => section.Value));
    }

    static ProgramDef ParseProgram(XElement p, IReadOnlyDictionary<string, string>? parentByChild = null)
    {
        var name = A(p, "Name") ?? "";
        var parent = A(p, "Parent") ?? (parentByChild is not null && parentByChild.TryGetValue(name, out var pn) ? pn : null);
        return new(
            name, A(p, "MainRoutineName"), A(p, "FaultRoutineName"),
            string.Equals(A(p, "Disabled"), "true", StringComparison.OrdinalIgnoreCase), parent,
            Tags(p.Element("Tags"), "Program:" + name),
            p.Elements("Routines").Elements("Routine").Select(ParseRoutine).ToList(), Desc(p),
            string.Equals(A(p, "UseAsFolder"), "true", StringComparison.OrdinalIgnoreCase));
    }

    static DataTypeDef ParseDataType(XElement d) => new(
        A(d, "Name") ?? "", A(d, "Family") ?? "", A(d, "Class") ?? "",
        d.Elements("Members").Elements("Member").Select(m => new MemberDef(
            A(m, "Name") ?? "", A(m, "DataType") ?? "", int.TryParse(A(m, "Dimension"), out var n) ? n : 0,
            string.Equals(A(m, "Hidden"), "true", StringComparison.OrdinalIgnoreCase), Desc(m),
            A(m, "Target"), int.TryParse(A(m, "BitNumber"), out var b) ? b : null, A(m, "ExternalAccess"))).ToList(),
        Desc(d));

    static AoiDef ParseAoi(XElement a)
    {
        var name = A(a, "Name") ?? "";
        var scope = "AOI:" + name;
        var pars = a.Elements("Parameters").Elements("Parameter").Select(p => new TagDef(
            A(p, "Name") ?? "", A(p, "DataType") ?? "", A(p, "Dimensions"), A(p, "TagType") ?? "Base",
            A(p, "AliasFor"), Desc(p), scope, A(p, "Usage"), A(p, "Radix"), A(p, "Constant"))).ToList();
        var locals = a.Elements("LocalTags").Elements("LocalTag").Select(p => new TagDef(
            A(p, "Name") ?? "", A(p, "DataType") ?? "", A(p, "Dimensions"), "Base",
            null, Desc(p), scope, "Local", A(p, "Radix"), null)).ToList();
        return new AoiDef(name, A(a, "Revision"), pars, locals,
            a.Elements("Routines").Elements("Routine").Select(ParseRoutine).ToList(), Desc(a),
            a.Name.LocalName == "EncodedData" || a.Element("EncodedData") is not null || a.Attribute("EncodedType") is not null ||
            a.Attributes().Any(x => x.Name.LocalName.EndsWith("SignatureID", StringComparison.OrdinalIgnoreCase) && x.Value is not ("" or "0")));
    }

    static ModuleDef ParseModule(XElement m)
    {
        var parentPort = A(m, "ParentModPortId");
        // 地址取「上行端口」上的 Address：背板模块是槽号，以太网模块是 IP
        var up = m.Elements("Ports").Elements("Port").FirstOrDefault(p => A(p, "Upstream") == "true");
        var suffixes = new List<string>();
        foreach (var conn in m.Descendants("Connection"))
        {
            if (conn.Element("InputTag") is not null) suffixes.Add("I");
            if (conn.Element("OutputTag") is not null) suffixes.Add("O");
        }
        if (m.Element("Communications")?.Element("ConfigTag") is not null) suffixes.Add("C");
        return new ModuleDef(A(m, "Name") ?? "", A(m, "CatalogNumber") ?? "", A(m, "ParentModule"), parentPort,
            up is null ? null : A(up, "Address"),
            string.Equals(A(m, "Inhibited"), "true", StringComparison.OrdinalIgnoreCase),
            suffixes.Distinct().ToList(), m);
    }
}
