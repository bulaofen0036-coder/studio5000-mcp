using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record Usage(string Container, string Routine, string RoutineType, int Index,
    string? Instruction, int? OperandIndex, string Access, string Operand, string Text)
{
    public int? Sheet { get; init; }
    public int? EmbeddedLine { get; init; }
}

public sealed record GraphTagEdit(int ElementId, int? Sheet, int? Line, string Kind, string Before, string After);
public sealed record GraphTagRename(XElement Content, IReadOnlyList<GraphTagEdit> Edits);

public static class CrossReference
{
    /// <summary>Plan graph edits on a copy, using the same operands and scopes as the reference scan.</summary>
    public static GraphTagRename? PlanGraphTagRename(ProjectModel model, string program, string routine,
        string scope, string oldName, string newName)
    {
        if (model.FindRoutine(program, routine) is not { Protected: false, Graph: { } graph }) return null;
        var content = new XElement(graph);
        var symbols = new Symbols(model);
        var matches = new Dictionary<XObject, (GraphLocation Location, HashSet<int> Offsets)>();
        GraphReferenceScan.Scan(content, symbols, (use, location) =>
        {
            if (use.RoutineTarget || use.Path.NameToken is not { } token || location.Source is null ||
                !ProjectModel.Cmp.Equals(token.Text, oldName) ||
                !ProjectModel.Cmp.Equals(symbols.Resolve(use.Path, program, null).Scope, scope)) return;
            if (scope == "Controller" && model.FindProgram(program)!.Tags.Any(t => ProjectModel.Cmp.Equals(t.Name, newName)))
                throw new ArgumentException($"{program}/{routine} 中程序标签 {newName} 会遮蔽改名后的控制器标签");
            if (!matches.TryGetValue(location.Source, out var match))
            {
                match = (location, []);
                matches.Add(location.Source, match);
            }
            match.Offsets.Add(token.Start - location.SourceOffset);
        });

        var edits = new List<GraphTagEdit>();
        foreach (var (source, (location, offsets)) in matches)
        {
            var after = location.Text;
            foreach (var offset in offsets.OrderDescending())
                after = after[..offset] + newName + after[(offset + oldName.Length)..];
            edits.Add(new(location.Index, location.Sheet, location.Line, location.Kind, location.Text, after));
            if (source is XAttribute attribute) attribute.Value = after;
            else if (source is XElement line) line.ReplaceNodes(new XCData(after));
        }
        return edits.Count == 0 ? null : new(content, edits);
    }

    public static IReadOnlyList<Usage> FindTagUsages(ProjectModel m, string tagName, string? program = null)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        tagName = tagName.Trim();
        var symbols = new Symbols(m);
        var tokens = LogicTokens.Lex(tagName, _ => 0);
        if (tokens.Count == 0 || !tokens[0].Name) return [];
        var i = 0;
        var target = LogicTokens.ReadPath(tagName, tokens, ref i, tokens.Count, []);
        if (i != tokens.Count) return [];
        var scope = program is null ? "Controller" : "Program:" + program;
        var expected = symbols.Resolve(target, program, null);
        if (!ProjectModel.Cmp.Equals(expected.Scope, scope) || expected.Error is not null) return [];
        var results = new List<Usage>();

        // Traverse all programs so explicit Program:Name.Tag references from other
        // programs can be found. Each operand is resolved in its own context.
        ScanRoutines(m, symbols, (site, use, index, text, location) =>
        {
            if (use.RoutineTarget) return;
            var binding = symbols.Resolve(use.Path, site.Program?.Name, site.Aoi?.Name);
            if (Matches(binding, scope, expected.Key))
                results.Add(new(site.Container, site.Routine.Name, site.Routine.Type, index, use.Mnemonic,
                    use.OperandIndex, InstructionCatalog.Access(use.Role), use.Path.Text, text)
                    { Sheet = location?.Sheet, EmbeddedLine = location?.Line });
        });
        return results;
    }

    internal static void ScanRoutines(ProjectModel m, Symbols symbols,
        Action<LogicRoutine, ReferenceUse, int, string, GraphLocation?> visit, Action<string>? aoiCall = null)
    {
        foreach (var site in AnalysisRoutines.Enumerate(m, new()))
        {
            if (site.Routine.Protected || site.Aoi is { Protected: true, Routines.Count: 0 }) continue;
            if (ProjectModel.Cmp.Equals(site.Routine.Type, "RLL"))
            {
                foreach (var rung in site.Routine.Rungs)
                    foreach (var instruction in RungText.Parse(rung.Text).Instructions)
                    {
                        if (aoiCall is not null && symbols.Aoi(instruction.Mnemonic) is not null) aoiCall(instruction.Mnemonic);
                        ReferenceScan.Rll(instruction, symbols, use => visit(site, use, rung.Number, rung.Text, null));
                    }
            }
            else if (ProjectModel.Cmp.Equals(site.Routine.Type, "ST"))
            {
                var texts = site.Routine.Lines.GroupBy(line => line.Number)
                    .ToDictionary(group => group.Key, group => group.First().Text);
                ReferenceScan.St(site.Routine.Lines, symbols,
                    use => visit(site, use, use.Path.Line, texts.GetValueOrDefault(use.Path.Line) ?? "", null), null,
                    aoiCall: aoiCall);
            }
            else if (site.Routine.Graph is { } graph)
                GraphReferenceScan.Scan(graph, symbols,
                    (use, location) => visit(site, use, location.Index, location.Text, location), aoiCall: aoiCall);
        }
    }

    private static bool Matches(Binding binding, string scope, string key)
    {
        for (var current = binding; current is not null; current = current.AliasTarget)
            if (ProjectModel.Cmp.Equals(current.Scope, scope) &&
                (ProjectModel.Cmp.Equals(current.Key, key) || current.Key.StartsWith(key + ".", StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }

    /// <summary>校验别名目标路径是否存在且成员/位号合法。返回 null 表示合法，否则返回错误原因。</summary>
    public static string? ValidateAliasTarget(ProjectModel m, string aliasFor, string? program, IReadOnlyDictionary<string, string>? batchTags = null)
    {
        if (string.IsNullOrWhiteSpace(aliasFor)) return "aliasFor 不能为空";
        var text = aliasFor.Trim();
        var tokens = LogicTokens.Lex(text, _ => 0);
        if (tokens.Count == 0 || !tokens[0].Name) return $"aliasFor「{aliasFor}」不是合法标签路径";
        var i = 0;
        var path = LogicTokens.ReadPath(text, tokens, ref i, tokens.Count, []);
        if (i != tokens.Count) return $"aliasFor「{aliasFor}」包含多余内容";
        if (batchTags is not null && batchTags.ContainsKey(path.Base))
            return null; // 同批次正在创建的基标签
        var symbols = new Symbols(m);
        var binding = symbols.Resolve(path, program, null);
        return binding.Error switch
        {
            null => null,
            "UNDEFINED_TAG" => $"别名目标「{aliasFor}」的基标签「{path.Base}」在{(program is null ? "控制器" : $"程序 {program} 或控制器")}作用域中不存在",
            "UNDEFINED_MEMBER" => $"别名目标「{aliasFor}」访问了不存在的成员",
            "INVALID_BIT" => $"别名目标「{aliasFor}」的位号非法或越界",
            "AOI_INOUT_EXTERNAL" => $"别名目标「{aliasFor}」不能指向 AOI 的 InOut 参数",
            var code => $"别名目标「{aliasFor}」校验失败：{code}",
        };
    }
}
