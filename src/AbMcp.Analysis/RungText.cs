using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record ParsedInstruction(string Mnemonic, IReadOnlyList<string> Operands, int Start, int Length);
public abstract record RungNode(int Start, int Length);
public sealed record RungInstructionNode(ParsedInstruction Instruction) : RungNode(Instruction.Start, Instruction.Length);
public sealed record RungBranchNode(IReadOnlyList<RungSequence> Arms, int Start, int Length) : RungNode(Start, Length);
public sealed record RungSequence(IReadOnlyList<RungNode> Nodes, int Start, int Length);
public sealed record ParsedRung(IReadOnlyList<ParsedInstruction> Instructions, IReadOnlyList<string> Errors)
{
    public RungSequence? Root { get; init; }
}
public sealed record RungSignature(int Minimum, int? Maximum, bool? CanTerminate = true);
public sealed record RungIssue(string Code, string Message, string? Instruction = null, string Severity = "error");

public static class RungText
{
    public static int Revision(ProjectModel model) => int.TryParse(model.SoftwareRevision.TrimStart('v', 'V').Split('.')[0], out var revision) ? revision : 37;
    public static string CanonicalText(string text)
    {
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < text.Length;)
        {
            if (text[i] is '\'' or '"')
            {
                int start = i;
                LogicTokens.SkipString(text, ref i);
                result.Append(text[start..i]);
            }
            else { if (!char.IsWhiteSpace(text[i])) result.Append(char.ToUpperInvariant(text[i])); i++; }
        }
        return result.ToString();
    }
    public static ParsedRung Parse(string neutralText)
    {
        ArgumentNullException.ThrowIfNull(neutralText);
        return new Parser(neutralText).Run();
    }

    public static IReadOnlyDictionary<string, RungSignature> AoiSignatures(ProjectModel model)
    {
        var result = new Dictionary<string, RungSignature>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in model.Doc.Root!.Elements("Controller").Elements("AddOnInstructionDefinitions").Elements()
            .Where(e => e.Name == "AddOnInstructionDefinition" || e.Name == "EncodedData" && (string?)e.Attribute("EncodedType") == "AddOnInstructionDefinition"))
        {
            var name = (string?)definition.Attribute("Name"); if (name is null) continue;
            if (definition.Name == "EncodedData" && definition.Element("Parameters") is null) { result[name] = new(1, null); continue; }
            var parameters = definition.Elements("Parameters").Elements("Parameter")
                .Where(p => (string?)p.Attribute("Name") is not ("EnableIn" or "EnableOut")).ToList();
            bool Required(System.Xml.Linq.XElement p) => (bool?)p.Attribute("Required") ?? (string?)p.Attribute("Usage") == "InOut";
            // RLL call operands contain the instance plus Required parameters only.
            // Visible optional parameters remain instance members, not extra call operands.
            var count = 1 + parameters.Count(Required);
            result[name] = new(count, count);
        }
        return result;
    }

    public static IReadOnlyList<RungIssue> Inspect(ParsedRung parsed, IReadOnlyDictionary<string, RungSignature>? aois = null, int revision = 37)
    {
        var issues = new List<RungIssue>();
        if (parsed.Errors.Count > 0 || parsed.Root is null) return issues;
        var signatures = new Dictionary<string, RungSignature>(StringComparer.OrdinalIgnoreCase);
        foreach (var instruction in parsed.Instructions)
        {
            if (!signatures.TryGetValue(instruction.Mnemonic, out var signature))
            {
                if (aois?.TryGetValue(instruction.Mnemonic, out signature) != true)
                {
                    var data = InstructionData.Get(instruction.Mnemonic);
                    if (data is null)
                    {
                        issues.Add(new("UNKNOWN_INSTRUCTION", $"Unknown V37 instruction or AOI '{instruction.Mnemonic}'.", instruction.Mnemonic));
                        signature = new(0, null);
                    }
                    else
                    {
                        var alias = (string?)data["aliasOf"];
                        if (revision >= 37 && alias is not null && (string?)data["languages"]?["RLL"]?["status"] == "fail")
                            issues.Add(new("RLL_LEGACY_SPELLING", $"本机 V37 原生编译拒绝旧 RLL 助记符 {instruction.Mnemonic}，请改用 {alias}。", instruction.Mnemonic));
                        var canonical = alias is null ? null : InstructionData.Get(alias);
                        var arity = data["rllArity"] ?? canonical?["rllArity"];
                        var count = InstructionCatalog.Count(instruction.Mnemonic);
                        var kind = (string?)(data["rllKind"] ?? canonical?["rllKind"]);
                        bool? terminal = kind switch { "input" => false, "output" => true, _ => null };
                        if (terminal is null && (string?)data["languages"]?["RLL"]?["status"] == "needs-hw")
                        {
                            terminal = true;
                            issues.Add(new("RLL_KIND_ASSUMED", "Conditional hardware instruction is treated as an output box; native hardware-context verification is still required.", instruction.Mnemonic, "warning"));
                        }
                        if (terminal is null && count is not null)
                            terminal = Enumerable.Range(0, count.Value).Any(i => InstructionCatalog.Role(instruction.Mnemonic, i) is 'w' or 'b');
                        signature = new((int?)arity?["min"] ?? count ?? 0, (int?)arity?["max"] ?? count, terminal);
                        if (arity is null && count is null)
                            issues.Add(new("RLL_ARITY_UNKNOWN", "Operand-count metadata is unavailable; native verification is required.", instruction.Mnemonic, "warning"));
                        if ((string?)data["languages"]?["RLL"]?["status"] == "not-applicable")
                            issues.Add(new("RLL_LANGUAGE", $"{instruction.Mnemonic} is not available as an RLL instruction.", instruction.Mnemonic));
                    }
                }
                signature ??= new(0, null);
                signatures[instruction.Mnemonic] = signature;
            }
            signature ??= new(0, null);
            if (instruction.Operands.Count < signature.Minimum || signature.Maximum is int max && instruction.Operands.Count > max)
                issues.Add(new("OPERAND_COUNT", $"{instruction.Mnemonic} expects {signature.Minimum}..{signature.Maximum?.ToString() ?? "*"} operands, found {instruction.Operands.Count}.", instruction.Mnemonic));
        }
        HashSet<bool?> Flow(RungSequence sequence, HashSet<bool?> incoming)
        {
            var state = new HashSet<bool?>(incoming);
            foreach (var node in sequence.Nodes)
            {
                if (node is RungInstructionNode instruction) state = [signatures[instruction.Instruction.Mnemonic].CanTerminate];
                else if (node is RungBranchNode branch)
                {
                    // V37 accepts empty wires, but rejects a single nonempty branch arm.
                    if (branch.Arms.Count == 1 && branch.Arms[0].Nodes.Count > 0)
                        issues.Add(new("RLL_SINGLE_BRANCH", $"A nonempty branch at {branch.Start} requires parallel arms."));
                    var joined = new HashSet<bool?>();
                    foreach (var arm in branch.Arms)
                    {
                        joined.UnionWith(Flow(arm, state));
                    }
                    state = joined;
                }
            }
            return state;
        }
        if (parsed.Instructions.Count == 0) issues.Add(new("RLL_EMPTY", "A rung must contain an instruction."));
        else
        {
            var endings = Flow(parsed.Root, [false]);
            if (endings.Contains(false)) issues.Add(new("RLL_OUTPUT", "Every path reaching the right rail must end in an output instruction."));
            if (endings.Contains(null)) issues.Add(new("RLL_METADATA_UNKNOWN", "Right-rail instruction kind is unknown; native verification is required.", Severity: "warning"));
        }
        return issues;
    }

    public static ParsedRung Validate(string text, IReadOnlyDictionary<string, RungSignature>? aois = null, int revision = 37)
    {
        var parsed = Parse(text);
        return parsed with { Errors = parsed.Errors.Concat(Inspect(parsed, aois, revision).Where(i => i.Severity == "error").Select(i => i.Message)).ToList() };
    }

    sealed class Parser(string text)
    {
        readonly List<ParsedInstruction> instructions = [];
        readonly List<string> errors = [];
        int position;
        public ParsedRung Run()
        {
            var root = Sequence(false, 0);
            if (position >= text.Length || text[position] != ';') errors.Add("Missing rung terminator ';'.");
            else position++;
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
            if (position != text.Length) errors.Add($"Unexpected text after semicolon at {position}.");
            return new(instructions, errors) { Root = root };
        }
        RungSequence Sequence(bool nested, int depth)
        {
            var start = position; var nodes = new List<RungNode>();
            while (position < text.Length)
            {
                var c = text[position];
                if (char.IsWhiteSpace(c)) { position++; continue; }
                if (c == ';' || nested && c is ',' or ']') break;
                if (c is ',' or ']') { errors.Add($"Unexpected branch token '{c}' at {position++}."); continue; }
                if (c == '[')
                {
                    var branchStart = position++;
                    if (depth >= 128) { errors.Add("Parser branch-depth budget exceeded (128)."); position = text.Length; break; }
                    var arms = new List<RungSequence>();
                    while (true)
                    {
                        arms.Add(Sequence(true, depth + 1));
                        if (position < text.Length && text[position] == ',') { position++; continue; }
                        break;
                    }
                    if (position >= text.Length || text[position] != ']') errors.Add($"Unclosed branch '[' at {branchStart}.");
                    else position++;
                    nodes.Add(new RungBranchNode(arms, branchStart, position - branchStart));
                    continue;
                }
                var instructionStart = position;
                if (!LogicTokens.IsNameStart(c)) { errors.Add($"Unexpected '{c}' at {position++}."); continue; }
                while (position < text.Length && LogicTokens.IsNamePart(text[position])) position++;
                var name = text[instructionStart..position].ToUpperInvariant();
                if (name is "BST" or "NXB" or "BND") errors.Add("BST/NXB/BND 请用 [ , ] 分支写法。");
                while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
                if (position == text.Length || text[position] != '(') { errors.Add($"Expected '(' after {name} at {position}."); continue; }
                var operands = Operands();
                if (operands is not null)
                {
                    var instruction = new ParsedInstruction(name, operands, instructionStart, position - instructionStart);
                    instructions.Add(instruction); nodes.Add(new RungInstructionNode(instruction));
                }
            }
            return new(nodes, start, position - start);
        }
        List<string>? Operands()
        {
            var delimiters = new Stack<char>(); delimiters.Push('(');
            var result = new List<string>(); var start = ++position;
            while (position < text.Length)
            {
                var c = text[position];
                if (c is '\'' or '"')
                {
                    if (!LogicTokens.SkipString(text, ref position)) errors.Add($"Unterminated string in operand at {start}.");
                    continue;
                }
                if (c is '(' or '[') delimiters.Push(c);
                if (c is ')' or ']')
                {
                    var opening = delimiters.Peek();
                    if (c == ')' && opening != '(' || c == ']' && opening != '[') { errors.Add($"Unmatched '{c}' in operand at {position++}."); return null; }
                    delimiters.Pop();
                    if (delimiters.Count == 0)
                    {
                        var last = text[start..position].Trim();
                        if (last.Length != 0 || result.Count != 0) result.Add(last);
                        position++; return result;
                    }
                }
                if (c == ',' && delimiters.Count == 1) { result.Add(text[start..position].Trim()); start = position + 1; }
                if (c == ';') { errors.Add($"Unclosed operand list at {start - 1}."); return null; }
                position++;
            }
            errors.Add($"Unclosed operand list at {start - 1}."); return null;
        }
    }
}
