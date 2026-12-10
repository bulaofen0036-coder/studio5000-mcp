using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server.Tools;

public static partial class GraphRoutineTools
{
    internal sealed record SfcSpec(SfcStep[] Steps, SfcTransition[]? Transitions, SfcStop[]? Stops,
        SfcBranch[]? Branches, SfcLink[]? Links);
    internal sealed record SfcStep(string Name, bool Initial, SfcAction[]? Actions, int? X, int? Y);
    internal sealed record SfcAction(string Name, string? Qualifier, string? St, int? PresetMs,
        string? PresetExpression, string? IndicatorTag, bool IsBoolean = false);
    internal sealed record SfcTransition(string Name, string Condition, int? X, int? Y, string? Operand);
    internal sealed record SfcStop(string Name, int? X, int? Y);
    internal sealed record SfcBranch(string Name, string Type, string Flow, string[] Legs, int? Y);
    internal sealed record SfcLink(string From, string To);

    internal static (XElement Content, XElement[] Tags) BuildSfc(SfcSpec spec, ProjectModel model, ProgramDef owner)
    {
        if (spec.Steps is null || spec.Steps.Count(step => step.Initial) != 1)
            throw new UserError("SFC 必须恰好有一个 initial:true 步。");
        var initial = spec.Steps.Single(step => step.Initial).Name;
        var content = EmptySfc();
        var elements = new Dictionary<string, XElement>(ProjectModel.Cmp);
        var tags = new Dictionary<string, XElement>(ProjectModel.Cmp);
        var symbols = new Dictionary<string, string>(ProjectModel.Cmp);
        var branchLegs = new Dictionary<string, (string Branch, int Ordinal)>(ProjectModel.Cmp);
        var branches = new Dictionary<string, SfcBranch>(ProjectModel.Cmp);
        var nextId = 0;
        var qualifiers = new Dictionary<string, string>
        {
            ["N"] = "NonStored", ["R"] = "Reset", ["S"] = "Stored", ["L"] = "TimeLimited", ["D"] = "TimeDelayed",
            ["P"] = "Pulse", ["P0"] = "PulseFallingEdge", ["P1"] = "PulseRisingEdge",
            ["SL"] = "StoredTimeLimited", ["SD"] = "StoredTimeDelayed", ["DS"] = "TimeDelayedStored",
        };
        foreach (var step in spec.Steps)
        {
            Tag(step.Name, "SFC_STEP");
            var xml = Node("Step", step.Name, step.X, step.Y);
            xml.Add(new XAttribute("Operand", step.Name), new XAttribute("InitialStep", step.Initial),
                new XAttribute("PresetUsesExpr", false), new XAttribute("LimitHighUsesExpr", false),
                new XAttribute("LimitLowUsesExpr", false), new XAttribute("ShowActions", true));
            foreach (var action in step.Actions ?? [])
            {
                var qualifier = action.Qualifier?.ToUpperInvariant() ?? "N";
                if (!qualifiers.TryGetValue(qualifier, out var nativeQualifier))
                    throw new UserError($"动作 {action.Name} 的限定符 {qualifier} 无效");
                var timed = qualifier is "L" or "D" or "SL" or "SD" or "DS";
                var hasPreset = !string.IsNullOrWhiteSpace(action.PresetExpression) || action.PresetMs is not null;
                if (timed != hasPreset || action.PresetMs is < 0 ||
                    (action.PresetMs is not null && !string.IsNullOrWhiteSpace(action.PresetExpression)))
                    throw new UserError($"动作 {action.Name} 的限定符 {qualifier} 与 preset 不匹配");
                if (action.IsBoolean && !string.IsNullOrWhiteSpace(action.St))
                    throw new UserError($"布尔动作 {action.Name} 不能包含 ST 体");
                if (qualifier == "R" && model.ResolveTag(owner.Name, action.Name) is null && !symbols.ContainsKey(action.Name) &&
                    !spec.Steps.SelectMany(st => st.Actions ?? []).Any(a => ProjectModel.Cmp.Equals(a.Name, action.Name) &&
                        a.Qualifier?.ToUpperInvariant() is "S" or "SL" or "SD" or "DS"))
                    throw new UserError($"复位动作 {action.Name} 没有对应的存储动作或已有标签");
                Tag(action.Name, "SFC_ACTION");
                if (!string.IsNullOrWhiteSpace(action.IndicatorTag) &&
                    CrossReference.ValidateAliasTarget(model, action.IndicatorTag, owner.Name) is { } error)
                    throw new UserError(error);
                var preset = action.PresetExpression ?? action.PresetMs?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                xml.Add(new XElement("Action", new XAttribute("ID", nextId++), new XAttribute("Operand", action.Name),
                    new XAttribute("Qualifier", nativeQualifier), new XAttribute("IsBoolean", action.IsBoolean),
                    new XAttribute("PresetUsesExpr", preset is not null),
                    action.IndicatorTag is null ? null : new XAttribute("IndicatorTag", action.IndicatorTag),
                    preset is null ? null : Code("Preset", Expression(preset)),
                    action.IsBoolean ? null : Code("Body", action.St ?? "")));
            }
        }
        foreach (var transition in spec.Transitions ?? [])
        {
            if (string.IsNullOrWhiteSpace(transition.Condition)) throw new UserError($"{transition.Name} 缺少转换条件");
            var xml = Node("Transition", transition.Name, transition.X, transition.Y);
            var operand = transition.Operand ?? transition.Name;
            if (transition.Operand is null) Tag(operand, "BOOL");
            else if (CrossReference.ValidateAliasTarget(model, operand, owner.Name) is { } error) throw new UserError(error);
            xml.Add(new XAttribute("Operand", operand), Code("Condition", Expression(transition.Condition)));
        }
        foreach (var stop in spec.Stops ?? [])
        {
            Tag(stop.Name, "SFC_STOP");
            Node("Stop", stop.Name, stop.X, stop.Y).SetAttributeValue("Operand", stop.Name);
        }
        foreach (var branch in spec.Branches ?? [])
        {
            var type = branch.Type?.ToUpperInvariant() switch
            {
                "SELECTION" => "Selection", "SIMULTANEOUS" => "Simultaneous",
                _ => throw new UserError($"{branch.Name} 的 type 只能是 Selection 或 Simultaneous"),
            };
            var flow = branch.Flow?.ToUpperInvariant() switch
            {
                "DIVERGE" => "Diverge", "CONVERGE" => "Converge",
                _ => throw new UserError($"{branch.Name} 的 flow 只能是 Diverge 或 Converge"),
            };
            if (branch.Legs is not { Length: >= 2 }) throw new UserError($"{branch.Name} 至少需要两条腿");
            var xml = Node("Branch", branch.Name, null, branch.Y);
            xml.SetAttributeValue("BranchType", type);
            xml.SetAttributeValue("BranchFlow", flow);
            if (type == "Selection" && flow == "Diverge") xml.SetAttributeValue("Priority", "Default");
            branches.Add(branch.Name, branch with { Type = type, Flow = flow });
            for (var ordinal = 0; ordinal < branch.Legs.Length; ordinal++)
            {
                var leg = branch.Legs[ordinal];
                xml.Add(Node("Leg", leg, null, null));
                branchLegs.Add(leg, (branch.Name, ordinal));
            }
        }

        var links = new List<SfcLink>();
        var incoming = new HashSet<string>(ProjectModel.Cmp);
        var outgoing = new HashSet<string>(ProjectModel.Cmp);
        foreach (var link in spec.Links ?? [])
        {
            if (string.IsNullOrWhiteSpace(link.From) || string.IsNullOrWhiteSpace(link.To) ||
                !elements.TryGetValue(link.From, out var from) || !elements.TryGetValue(link.To, out var to))
                throw new UserError($"SFC 线端点不存在：{link.From} → {link.To}");
            if (from == to || from.Name == "Stop" || !outgoing.Add(link.From) || !incoming.Add(link.To))
                throw new UserError($"SFC 连接无效或端点重复：{link.From} → {link.To}。多路连接请使用 Branch。");
            if (BranchFlow(link.From) == "Diverge" || BranchFlow(link.To) == "Converge" ||
                LegFlow(link.From) == "Converge" || LegFlow(link.To) == "Diverge")
                throw new UserError($"SFC 分支方向与连接不符：{link.From} → {link.To}");
            links.Add(link);
        }
        var byFrom = links.ToDictionary(link => link.From, link => link.To, ProjectModel.Cmp);
        var coordinates = new Dictionary<string, (int Depth, int Lane)>(ProjectModel.Cmp);
        var queue = new Queue<(string Key, int Depth, int Lane)>();
        queue.Enqueue((initial, 0, 0));
        while (queue.TryDequeue(out var point))
        {
            if (!coordinates.TryAdd(point.Key, (point.Depth, point.Lane))) continue;
            if (byFrom.TryGetValue(point.Key, out var target)) queue.Enqueue((target, point.Depth + 1, point.Lane));
            if (branches.TryGetValue(point.Key, out var branch) && branch.Flow == "Diverge")
                foreach (var leg in branch.Legs) queue.Enqueue((leg, point.Depth, point.Lane + branchLegs[leg].Ordinal));
            if (branchLegs.TryGetValue(point.Key, out var parent) && branches[parent.Branch].Flow == "Converge")
                queue.Enqueue((parent.Branch, point.Depth, Math.Max(0, point.Lane - parent.Ordinal)));
        }
        if (coordinates.Count != elements.Count)
            throw new UserError("SFC 从初始步无法到达：" + string.Join(", ", elements.Keys.Except(coordinates.Keys, ProjectModel.Cmp)));
        foreach (var (key, element) in elements)
        {
            if (element.Name == "Leg") continue;
            var (depth, lane) = coordinates[key];
            if (element.Attribute("X") is null && element.Name != "Branch") element.SetAttributeValue("X", 120 + 210 * lane);
            if (element.Attribute("Y") is null) element.SetAttributeValue("Y", 80 + 120 * depth);
            if (element.Name != "Branch")
            {
                element.SetAttributeValue("HideDesc", true);
                element.SetAttributeValue("DescX", (int)element.Attribute("X")! + 65);
                element.SetAttributeValue("DescY", (int)element.Attribute("Y")!);
                element.SetAttributeValue("DescWidth", 0);
            }
        }
        foreach (var kind in new[] { "Step", "Transition", "Branch", "Stop" })
            content.Add(elements.Values.Where(e => e.Name == kind));
        foreach (var link in links)
            content.Add(new XElement("DirectedLink", new XAttribute("FromID", (int)elements[link.From].Attribute("ID")!),
                new XAttribute("ToID", (int)elements[link.To].Attribute("ID")!), new XAttribute("Show", true)));
        return (content, tags.Values.ToArray());

        string? BranchFlow(string key) => branches.GetValueOrDefault(key)?.Flow;
        string? LegFlow(string key) => branchLegs.TryGetValue(key, out var leg) ? BranchFlow(leg.Branch) : null;

        XElement Node(string kind, string key, int? x, int? y)
        {
            Ops.RequireName(key, "SFC 节点");
            if (x is < 0 || y is < 0) throw new UserError($"{key} 坐标不能为负");
            var xml = new XElement(kind, new XAttribute("ID", nextId++),
                x is null ? null : new XAttribute("X", x), y is null ? null : new XAttribute("Y", y));
            if (!elements.TryAdd(key, xml)) throw new UserError($"SFC 节点重名：{key}");
            return xml;
        }

        void Tag(string name, string type)
        {
            Ops.RequireName(name, "SFC 标签");
            if (symbols.TryGetValue(name, out var previous) && previous != type) throw new UserError($"SFC 标签 {name} 类型冲突");
            symbols[name] = type;
            if (model.ResolveTag(owner.Name, name) is { } existing)
            {
                if (existing.TagType != "Base" || !ProjectModel.Cmp.Equals(existing.DataType, type) || existing.IsArray)
                    throw new UserError($"已有标签 {name} 必须是 {type} 标量基标签");
            }
            else
                tags.TryAdd(name, new XElement("Tag", new XAttribute("Name", name), new XAttribute("Use", "Target"),
                    new XAttribute("DataType", type), new XAttribute("TagType", "Base"), new XAttribute("ExternalAccess", "Read/Write")));
        }
    }

    private static XElement Code(string section, string source) =>
        new(section, new XElement("STContent", source.ReplaceLineEndings("\n").Split('\n').Select((line, number) =>
            new XElement("Line", new XAttribute("Number", number), new XCData(line)))));

    private static string Expression(string expression) => expression.TrimEnd().TrimEnd(';').TrimEnd();
}
