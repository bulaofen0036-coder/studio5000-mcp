namespace AbMcp.Analysis;

public sealed record Diagnostic(string Severity, string Code, string Message, string? Container, string? Routine,
    string? RoutineType, int? Rung, int? Line, string? Instruction, int? OperandIndex, string? Operand, string? Text)
{
    public int? ElementId { get; init; }
    public int? Sheet { get; init; }
}
public sealed record CheckScope(string? Program = null, string? Routine = null, string? Aoi = null);
public sealed record CheckReport(IReadOnlyList<Diagnostic> Diagnostics, int RoutinesChecked, int RungsChecked,
    int StLinesChecked, IReadOnlyList<string> Skipped);

public static class StaticChecker
{
    public static CheckReport Check(ProjectModel m, CheckScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(m);
        scope ??= new();
        var diagnostics = new List<Diagnostic>();
        var skipped = new List<string>();
        var symbols = new Symbols(m);
        var signatures = RungText.AoiSignatures(m);
        var revision = RungText.Revision(m);
        var routines = 0;
        var rungs = 0;
        var lines = 0;
        foreach (var site in AnalysisRoutines.Enumerate(m, scope))
        {
            var routine = site.Routine;
            switch (routine.Type.ToUpperInvariant())
            {
                case "RLL" when !routine.Protected:
                    routines++;
                    foreach (var rung in routine.Rungs)
                    {
                        rungs++;
                        CheckRung(signatures, revision, site, rung, symbols, diagnostics);
                    }
                    break;
                case "ST" when !routine.Protected:
                    routines++;
                    lines += routine.Lines.Count;
                    CheckSt(site, symbols, diagnostics);
                    break;
                case "FBD" or "SFC" when !routine.Protected && routine.Graph is not null:
                    routines++;
                    CheckGraph(site, symbols, diagnostics);
                    break;
                default:
                    skipped.Add($"{site.Container}/{routine.Name} ({(routine.Protected ? "protected" : routine.Type)})");
                    break;
            }
        }

        if (scope.Program is null)
            foreach (var aoi in m.Aois.Where(a => a.Protected && a.Routines.Count == 0 &&
                         (scope.Aoi is null || ProjectModel.Cmp.Equals(scope.Aoi, a.Name))))
                skipped.Add($"AOI:{aoi.Name} (protected)");
        return new(diagnostics, routines, rungs, lines, skipped);
    }

    public static IReadOnlyList<object> CheckRllArrayBounds(ProjectModel model, string program, IReadOnlyList<ParsedRung> rungs)
    {
        var symbols = new Symbols(model);
        var errors = new List<object>();
        for (var index = 0; index < rungs.Count; index++)
        foreach (var instruction in rungs[index].Instructions)
            ReferenceScan.Rll(instruction, symbols, use =>
            {
                if (symbols.DirectArrayBoundsError(use.Path, program, null) is { } message)
                    errors.Add(new { index, instruction = use.Mnemonic, operand = use.Path.Text, message });
            });
        return errors;
    }

    private static void CheckRung(IReadOnlyDictionary<string, RungSignature> signatures, int revision, LogicRoutine site, RungDef rung, Symbols symbols, List<Diagnostic> diagnostics)
    {
        void Add(string code, string message, string? instruction = null, int? operandIndex = null, string? operand = null, string severity = "error") =>
            diagnostics.Add(new(severity, code, message, site.Container, site.Routine.Name, "RLL", rung.Number, null,
                instruction, operandIndex, operand, rung.Text));

        var parsed = RungText.Parse(rung.Text);
        foreach (var error in parsed.Errors) Add("RLL_SYNTAX", error);
        foreach (var issue in RungText.Inspect(parsed, signatures, revision)) Add(issue.Code, issue.Message, issue.Instruction, severity: issue.Severity);
        foreach (var instruction in parsed.Instructions)
        {
            var name = instruction.Mnemonic;
            var aoi = symbols.Aoi(name);
            if (name == "JSR" && instruction.Operands.Count > 0 &&
                !HasRoutine(site, instruction.Operands[0]))
            {
                var target = instruction.Operands[0];
                Add("JSR_TARGET_MISSING", $"Routine '{target}' does not exist in {site.Container}.", name, 0, target);
            }

            var requiredType = name switch { "TON" or "TOF" or "RTO" => "TIMER", "CTU" or "CTD" => "COUNTER", _ => null };
            var sawFirstOperand = false;
            ReferenceScan.Rll(instruction, symbols, use =>
            {
                var binding = symbols.Resolve(use.Path, site.Program?.Name, site.Aoi?.Name);
                if (use.OperandIndex == 0) sawFirstOperand = true;
                if (binding.Error is { } code)
                    Add(code, MissingMessage(code, use.Path.Text), name, use.OperandIndex, use.Path.Text);
                else if (symbols.DirectArrayBoundsError(use.Path, site.Program?.Name, site.Aoi?.Name) is { } bounds)
                    Add("ARRAY_INDEX_OUT_OF_BOUNDS", bounds, name, use.OperandIndex, use.Path.Text);
                else if (requiredType is not null && use.OperandIndex == 0 && use.WholeOperand &&
                         binding.DataType is { } actual && !ProjectModel.Cmp.Equals(actual, requiredType))
                    Add("OPERAND_TYPE", $"{name} requires {requiredType} at operand 1, found {actual}.",
                        name, 0, use.Path.Text);
            });
            if (requiredType is not null && !sawFirstOperand && instruction.Operands.Count > 0 &&
                instruction.Operands[0] is not ("" or "?"))
                Add("OPERAND_TYPE", $"{name} requires a {requiredType} tag at operand 1.",
                    name, 0, instruction.Operands[0]);
        }
    }

    private static void CheckSt(LogicRoutine site, Symbols symbols, List<Diagnostic> diagnostics)
    {
        var texts = site.Routine.Lines.GroupBy(line => line.Number).ToDictionary(group => group.Key, group => group.First().Text);
        void Add(string code, string message, int line, string? instruction = null, int? index = null, string? operand = null) =>
            diagnostics.Add(new("error", code, message, site.Container, site.Routine.Name, "ST", null, line,
                instruction, index, operand, texts.GetValueOrDefault(line)));

        ReferenceScan.St(site.Routine.Lines, symbols, use =>
        {
            if (use.RoutineTarget)
            {
                if (!HasRoutine(site, use.Path.Text))
                    Add("JSR_TARGET_MISSING", $"Routine '{use.Path.Text}' does not exist in {site.Container}.",
                        use.Path.Line, "JSR", 0, use.Path.Text);
                return;
            }
            var binding = symbols.Resolve(use.Path, site.Program?.Name, site.Aoi?.Name);
            if (binding.Error is { } error)
                Add(error is "UNDEFINED_MEMBER" or "AOI_INOUT_EXTERNAL" ? error : "ST_UNDEFINED", MissingMessage(error, use.Path.Text),
                    use.Path.Line, use.Mnemonic, use.OperandIndex, use.Path.Text);
            // 整数组当标量用（表达式、赋值、COP/CPS 操作数）：编译报 RxCMP_E_AUDIT_MUSTBEDISCRETE
            else if (binding.IsArray && !use.Path.EndsIndexed && use.Mnemonic is null or "COP" or "CPS")
                Add("ARRAY_NOT_INDEXED", $"'{use.Path.Text}' is a whole array; Logix needs an element here (e.g. {use.Path.Text}[0]).",
                    use.Path.Line, use.Mnemonic, use.OperandIndex, use.Path.Text);
        }, (line, message) => Add("ST_SYNTAX", message, line));
    }

    private static void CheckGraph(LogicRoutine site, Symbols symbols, List<Diagnostic> diagnostics)
    {
        if (site.Routine.Graph is not { } graph) return;
        void Add(string code, string message, GraphLocation location, string? operand = null) =>
            diagnostics.Add(new("error", code, message, site.Container, site.Routine.Name, site.Routine.Type,
                null, location.Line, location.Kind, null, operand, location.Text) { ElementId = location.Index, Sheet = location.Sheet });
        GraphReferenceScan.Scan(graph, symbols, (use, location) =>
        {
            if (use.RoutineTarget)
            {
                if (!HasRoutine(site, use.Path.Text))
                    Add("JSR_TARGET_MISSING", $"Routine '{use.Path.Text}' does not exist in {site.Container}.", location, use.Path.Text);
                return;
            }
            var binding = symbols.Resolve(use.Path, site.Program?.Name, site.Aoi?.Name);
            if (binding.Error is { } error)
                Add(error, MissingMessage(error, use.Path.Text), location, use.Path.Text);
        }, (message, location) => Add("ST_SYNTAX", message, location));
    }

    private static bool HasRoutine(LogicRoutine site, string name) =>
        (site.Program?.Routines ?? site.Aoi?.Routines ?? []).Any(r => ProjectModel.Cmp.Equals(r.Name, name));

    private static string MissingMessage(string code, string operand) => code switch
    {
        "UNDEFINED_MEMBER" => $"Member or bit in '{operand}' is not defined for its type.",
        "AOI_INOUT_EXTERNAL" => $"'{operand}' reaches an AOI InOut parameter through the instance; InOut is a reference, not an instance member.",
        _ => $"'{operand}' does not resolve to a tag in this scope.",
    };
}

internal static class AnalysisRoutines
{
    public static IEnumerable<LogicRoutine> Enumerate(ProjectModel m, CheckScope scope)
    {
        if (scope.Aoi is null)
            foreach (var program in m.Programs.Where(p => Matches(scope.Program, p.Name)))
                foreach (var routine in program.Routines.Where(r => Matches(scope.Routine, r.Name)))
                    yield return new("Program:" + program.Name, program, null, routine);

        if (scope.Program is null)
            foreach (var aoi in m.Aois.Where(a => Matches(scope.Aoi, a.Name)))
                foreach (var routine in aoi.Routines.Where(r => Matches(scope.Routine, r.Name)))
                    yield return new("AOI:" + aoi.Name, null, aoi, routine);
    }

    private static bool Matches(string? filter, string name) => filter is null || ProjectModel.Cmp.Equals(filter, name);
}
