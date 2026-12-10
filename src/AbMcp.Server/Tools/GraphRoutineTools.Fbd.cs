using System.Text.Json;
using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server.Tools;

public static partial class GraphRoutineTools
{
    internal sealed record FbdSpec(FbdSheet[] Sheets);
    internal sealed record FbdSheet(string Name, FbdNode[] Nodes, FbdWire[]? Wires, string? Description);
    internal sealed record FbdNode(string Key, string Kind, string? Type, string? Operand, string? Connector,
        int? X, int? Y, string[]? VisiblePins, Dictionary<string, string>? InOut,
        Dictionary<string, string>? Arrays, string? AutotuneTag);
    internal sealed record FbdWire(string From, string To, string? FromPin, string? ToPin, bool Feedback = false);
    private sealed record FbdPins(string[]? Input, string[]? Output);

    private static readonly Lazy<Dictionary<string, Dictionary<string, FbdPins>>> NativeFbdPins = new(() =>
    {
        using var stream = typeof(GraphRoutineTools).Assembly.GetManifestResourceStream("AbMcp.Server.fbd_pins_v37.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, FbdPins>>>(stream, J.In)!;
    });

    internal static XElement BuildFbd(FbdSpec spec, ProjectModel model, ProgramDef owner)
    {
        if (spec.Sheets is not { Length: > 0 }) throw new UserError("FBD 至少需要一个图页。");
        var result = EmptyFbd();
        result.RemoveNodes();
        var sheetNames = new HashSet<string>(ProjectModel.Cmp);
        var connectorNames = new HashSet<string>(ProjectModel.Cmp);
        var inputConnectors = new HashSet<string>(ProjectModel.Cmp);
        var number = 0;
        var nextId = 0;
        foreach (var sheet in spec.Sheets)
        {
            Ops.RequireName(sheet.Name, "FBD 图页名");
            if (!sheetNames.Add(sheet.Name)) throw new UserError($"重复的 FBD 图页 {sheet.Name}");
            var xml = new XElement("Sheet", new XAttribute("Number", ++number),
                L5xBuilder.Cdata("Description", sheet.Description is null ? sheet.Name : sheet.Name + "\n" + sheet.Description));
            var nodes = new Dictionary<string, (int Id, XElement Element, FbdPins Pins)>(ProjectModel.Cmp);
            var nextRow = new Dictionary<int, int>();
            foreach (var node in sheet.Nodes ?? throw new UserError($"图页 {sheet.Name} 缺少 nodes"))
            {
                if (string.IsNullOrWhiteSpace(node.Key) || nodes.ContainsKey(node.Key))
                    throw new UserError($"图页 {sheet.Name} 存在空或重复的 node key {node.Key}");
                var kind = node.Kind?.ToUpperInvariant() switch
                {
                    "IREF" => "IRef", "OREF" => "ORef", "ICON" => "ICon", "OCON" => "OCon",
                    "BLOCK" => "Block", "FUNCTION" => "Function", "ADDONINSTRUCTION" => "AddOnInstruction",
                    _ => throw new UserError($"未知 FBD 节点类型 {node.Kind}"),
                };
                var id = nextId++;
                var column = kind is "IRef" or "ICon" ? 0 : kind is "ORef" or "OCon" ? 2 : 1;
                var row = nextRow.GetValueOrDefault(column);
                nextRow[column] = row + 1;
                int x = node.X ?? (60 + column * 270), y = node.Y ?? (60 + row * 90);
                if (x < 0 || y < 0) throw new UserError($"{node.Key} 坐标不能为负");
                var element = new XElement(kind, new XAttribute("ID", id), new XAttribute("X", x), new XAttribute("Y", y));
                FbdPins pins;
                switch (kind)
                {
                    case "IRef":
                    case "ORef":
                        if (string.IsNullOrWhiteSpace(node.Operand)) throw new UserError($"{node.Key} 需要 operand");
                        var error = CrossReference.ValidateAliasTarget(model, node.Operand, owner.Name);
                        var literal = kind == "IRef" && FbdLiteral(node.Operand);
                        if (error is not null && !literal) throw new UserError($"{node.Key}: {error}");
                        element.SetAttributeValue("Operand", node.Operand);
                        pins = kind == "IRef" ? new([], [""]) : new([""], []);
                        break;
                    case "ICon":
                    case "OCon":
                        var connector = node.Connector ?? throw new UserError($"{node.Key} 需要 connector");
                        Ops.RequireName(connector, "FBD 连接器");
                        if (kind == "OCon" && !connectorNames.Add(connector))
                            throw new UserError($"重复的 OCon {connector}");
                        if (kind == "ICon") inputConnectors.Add(connector);
                        element.SetAttributeValue("Name", connector);
                        pins = kind == "ICon" ? new([], [""]) : new([""], []);
                        break;
                    default:
                        pins = ConfigureFbdInstruction(node, element, model, owner);
                        break;
                }
                nodes.Add(node.Key, (id, element, pins));
            }

            var wires = new List<XElement>();
            var visible = nodes.ToDictionary(kv => kv.Value.Id, _ => new HashSet<string>(ProjectModel.Cmp));
            var destinations = new HashSet<(int, string)>();
            foreach (var wire in sheet.Wires ?? [])
            {
                if (wire.From is null || wire.To is null || !nodes.TryGetValue(wire.From, out var source) ||
                    !nodes.TryGetValue(wire.To, out var target))
                    throw new UserError($"FBD 线端点不存在：{wire.From} → {wire.To}");
                var fromPin = FbdPin(source.Pins.Output, wire.FromPin, wire.From, "输出");
                var toPin = FbdPin(target.Pins.Input, wire.ToPin, wire.To, "输入");
                if (!destinations.Add((target.Id, toPin))) throw new UserError($"{wire.To}.{toPin} 不能接多个源");
                if (!wire.Feedback && source.Id == target.Id) throw new UserError("FBD 自反馈必须标记 feedback:true");
                if (fromPin.Length > 0) visible[source.Id].Add(fromPin);
                if (toPin.Length > 0) visible[target.Id].Add(toPin);
                wires.Add(new XElement(wire.Feedback ? "FeedbackWire" : "Wire",
                    new XAttribute("FromID", source.Id), fromPin.Length == 0 ? null : new XAttribute("FromParam", fromPin),
                    new XAttribute("ToID", target.Id), toPin.Length == 0 ? null : new XAttribute("ToParam", toPin)));
            }
            foreach (var (id, element, pins) in nodes.Values.Where(n => n.Element.Name == "Block" || n.Element.Name == "AddOnInstruction"))
            {
                var ordered = (pins.Input ?? []).Concat(pins.Output ?? []).Where(visible[id].Contains).ToList();
                var requested = ((string?)element.Attribute("VisiblePins"))?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
                if (ordered.Count + requested.Length > 0)
                    element.SetAttributeValue("VisiblePins", string.Join(' ', requested.Concat(ordered).Distinct(ProjectModel.Cmp)));
            }
            string[] order = ["IRef", "ORef", "ICon", "OCon", "Block", "Function", "AddOnInstruction"];
            xml.Add(nodes.Values.OrderBy(n => Array.IndexOf(order, n.Element.Name.LocalName)).Select(n => n.Element));
            xml.Add(wires.OrderBy(w => w.Name == "FeedbackWire"));
            result.Add(xml);
        }
        if (!inputConnectors.IsSubsetOf(connectorNames))
            throw new UserError("缺少对应 OCon：" + string.Join(", ", inputConnectors.Except(connectorNames, ProjectModel.Cmp)));
        return result;
    }

    private static FbdPins ConfigureFbdInstruction(FbdNode node, XElement element, ProjectModel model, ProgramDef owner)
    {
        var type = node.Type?.ToUpperInvariant() ?? throw new UserError($"{node.Key} 需要 type");
        if (element.Name == "Function" && type.EndsWith("__F", StringComparison.Ordinal))
            type = type[..^3];
        FbdPins pins;
        if (element.Name == "AddOnInstruction")
        {
            var aoi = model.FindAoi(type) ?? throw new UserError($"没有 AOI {node.Type}");
            RequireInstance(aoi.Name);
            element.SetAttributeValue("Name", aoi.Name);
            pins = new(["EnableIn", .. aoi.Parameters.Where(p => p.Usage == "Input").Select(p => p.Name)],
                ["EnableOut", .. aoi.Parameters.Where(p => p.Usage == "Output").Select(p => p.Name)]);
            var inOut = node.InOut ?? [];
            foreach (var argument in inOut)
            {
                var parameter = aoi.Parameters.FirstOrDefault(p => p.Usage == "InOut" && ProjectModel.Cmp.Equals(p.Name, argument.Key))
                    ?? throw new UserError($"{aoi.Name} 没有 InOut 参数 {argument.Key}");
                var error = CrossReference.ValidateAliasTarget(model, argument.Value, owner.Name);
                if (error is not null) throw new UserError(error);
                element.Add(new XElement("InOutParameter", new XAttribute("Name", parameter.Name), new XAttribute("Argument", argument.Value)));
            }
            if (aoi.Parameters.Any(p => p.Usage == "InOut" && !inOut.Keys.Contains(p.Name, ProjectModel.Cmp)))
                throw new UserError($"{aoi.Name} 的 InOut 参数必须提供实际标签");
        }
        else
        {
            var entry = InstructionData.Get(type);
            if (entry?["languages"]?["FBD"]?["supported"]?.GetValue<bool>() != true &&
                entry?["nativeSupported"]?["FBD"]?.GetValue<bool>() != true)
                throw new UserError($"{type} 不是目录中支持 FBD 的 V37 指令");
            var block = element.Name == "Block";
            if (NativeFbdPins.Value.GetValueOrDefault(type)?.GetValueOrDefault(block ? "block" : "function") is not { } documented)
                throw new UserError($"{type} 缺少此 FBD 节点类型的 V37 方向引脚资料");
            pins = documented;
            element.SetAttributeValue("Type", block ? type : type + "__F");
            if (block)
            {
                var expected = entry?["operandsByLanguage"]?["FBD"]?[0]?["types"]?[0]?.GetValue<string>();
                RequireInstance(expected);
            }
            else if (node.Operand is not null || node.VisiblePins is { Length: > 0 })
                throw new UserError($"{type} Function 使用固定引脚且没有实例标签");
            if (node.AutotuneTag is not null)
            {
                if (!block || type != "PIDE") throw new UserError("autotuneTag 只适用于 PIDE Block");
                element.SetAttributeValue("AutotuneTag", node.AutotuneTag);
            }
            foreach (var (name, operand) in node.Arrays ?? [])
            {
                if (!block || !(type switch
                    {
                        "DEDT" => new[] { "Storage" }, "MAVE" => ["Storage", "Weight"],
                        "FGEN" => ["X1", "Y1", "X2", "Y2"], "RMPS" => ["RampValue", "SoakValue", "SoakTime"], _ => [],
                    }).Contains(name, ProjectModel.Cmp))
                    throw new UserError($"{type} 没有数组配置 {name}");
                element.Add(new XElement("Array", new XAttribute("Name", name), new XAttribute("Operand", operand)));
            }
        }
        if (node.VisiblePins is { Length: > 0 } requested)
            element.SetAttributeValue("VisiblePins", string.Join(' ', requested.Select(pin => FbdPin(
                (pins.Input ?? []).Concat(pins.Output ?? []), pin, node.Key, "可见"))));
        return pins;

        void RequireInstance(string? expected)
        {
            if (string.IsNullOrWhiteSpace(node.Operand)) throw new UserError($"{node.Key} 需要实例标签 operand");
            var tag = model.ResolveTag(owner.Name, node.Operand);
            if (tag is null || tag.IsArray || (expected is not null && !ProjectModel.Cmp.Equals(tag.DataType, expected)))
                throw new UserError($"{node.Key} 实例 {node.Operand} 必须是 {expected ?? "合法"} 标量标签");
            element.SetAttributeValue("Operand", tag.Name);
        }
    }

    private static string FbdPin(IEnumerable<string>? pins, string? requested, string node, string direction)
    {
        if (pins is null) throw new UserError($"{node} 缺少方向引脚资料");
        var known = pins as string[] ?? pins.ToArray();
        if (requested is null && known.Length == 1) return known[0];
        return pins.FirstOrDefault(p => ProjectModel.Cmp.Equals(p, requested))
            ?? throw new UserError($"{node} 的{direction}引脚 {requested ?? "(未指定)"} 无效。允许值：{string.Join(", ", pins)}");
    }

    private static bool FbdLiteral(string value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) || ProjectModel.Cmp.Equals(value, "TRUE") || ProjectModel.Cmp.Equals(value, "FALSE") ||
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^(?:2#[01_]+|8#[0-7_]+|16#[0-9A-Fa-f_]+)$");
}
