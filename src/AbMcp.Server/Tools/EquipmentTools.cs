using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class EquipmentTools
{
    [McpServerTool(Name = "ReadEquipment", ReadOnly = true), Description("读 EquipmentPhase 或 EquipmentSequence 的程序、标签与例程 L5X 结构。")]
    public static Task<CallToolResult> ReadEquipment(Session s, string kind, string? name = null) =>
        Tool.Run(s, nameof(ReadEquipment), async _ =>
        {
            var type = ProgramType(kind);
            var model = await s.ModelAsync();
            var objects = Programs(model.Doc).Where(e => IsType(e, type) &&
                (name is null || ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name))).ToArray();
            if (name is not null && objects.Length == 0) throw new UserError($"没有 {kind} {name}");
            return new { kind, total = objects.Length, objects = objects.Select(GraphRoutineTools.ReadElement) };
        });

    [McpServerTool(Name = "ImportEquipment"), Description("从 V37 局部 L5X 导入一个 EquipmentPhase 或 EquipmentSequence。保留文件内依赖；默认保留同名现有对象。")]
    public static Task<CallToolResult> ImportEquipment(Session s, string kind, string file, bool replace = false) =>
        Tool.Run(s, nameof(ImportEquipment), async _ =>
        {
            var type = ProgramType(kind);
            if (!File.Exists(file)) throw new UserError($"没有 L5X {file}");
            var doc = XDocument.Load(file);
            var root = doc.Root;
            if (root?.Name != "RSLogix5000Content" || !((string?)root.Attribute("SoftwareRevision") ?? "").StartsWith("37.", StringComparison.Ordinal) ||
                (string?)root.Attribute("ContainsContext") != "true" ||
                (string?)root.Attribute("TargetType") is not ("Controller" or "Program" or "EquipmentPhase" or "EquipmentSequence"))
                throw new UserError("需要 V37、ContainsContext=true 的局部 Equipment L5X");
            if (doc.Descendants().Any(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Use"), "Delete")))
                throw new UserError("Equipment 导入片段不能包含 Use=Delete");
            var targets = Programs(doc).Where(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Use"), "Target")).ToArray();
            if (targets.Length != 1 || !IsType(targets[0], type)) throw new UserError($"要求恰好一个 {kind} 目标程序");
            var name = (string?)targets[0].Attribute("Name") ?? "";
            Ops.RequireName(name, "设备程序");
            var model = await s.ModelAsync();
            var existing = Programs(model.Doc).FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));
            if (existing is not null && (!replace || !IsType(existing, type)))
                throw new UserError($"{name} 已存在。只有相同类型对象可用 replace=true 替换。");
            if (replace)
                foreach (var dependency in doc.Descendants().Where(e => (string?)e.Attribute("Use") == "Target" && e != targets[0]
                    && !e.Ancestors().Contains(targets[0])))
                    throw new UserError($"覆盖时不允许额外 Target 依赖 {dependency.Name}");
            var import = await Ops.ImportFragment(s, doc, "equipment", overwrite: replace);
            s.MarkChanged("equipment", name, null, kind);
            var actual = Programs((await s.ModelAsync()).Doc).FirstOrDefault(e => IsType(e, type) &&
                ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name))
                ?? throw new UserError($"SDK 导入后未回读到 {kind} {name}");
            return new { import, equipment = GraphRoutineTools.ReadElement(actual) };
        });

    private static IEnumerable<XElement> Programs(XDocument doc) =>
        doc.Root!.Elements("Controller").Elements("Programs").Elements("Program");
    private static bool IsType(XElement e, string type) => ProjectModel.Cmp.Equals((string?)e.Attribute("Type"), type);
    private static string ProgramType(string kind) => kind?.ToUpperInvariant() switch
    {
        "EQUIPMENTPHASE" => "EquipmentPhase",
        "EQUIPMENTSEQUENCE" => "Sequence",
        _ => throw new UserError("kind 只能是 EquipmentPhase 或 EquipmentSequence"),
    };
}
