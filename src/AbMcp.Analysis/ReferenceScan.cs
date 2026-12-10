namespace AbMcp.Analysis;

internal sealed record ReferenceUse(TagPath Path, string? Mnemonic, int? OperandIndex, char Role,
    bool WholeOperand = false, bool RoutineTarget = false);

internal static class ReferenceScan
{
    private static readonly HashSet<string> Reserved = new(
        """
        IF THEN ELSIF ELSE END_IF CASE OF END_CASE FOR TO BY DO END_FOR WHILE END_WHILE
        REPEAT UNTIL END_REPEAT RETURN EXIT CONTINUE TRUE FALSE AND OR XOR NOT MOD
        BOOL SINT INT DINT LINT USINT UINT UDINT ULINT REAL LREAL STRING BYTE WORD DWORD LWORD
        VAR VAR_INPUT VAR_OUTPUT VAR_IN_OUT VAR_TEMP END_VAR RETAIN CONSTANT
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), ProjectModel.Cmp);

    private static readonly HashSet<string> StFunctions = new(
        ["ABS", "ACOS", "ASIN", "ATAN", "ATAN2", "COS", "SIN", "TAN", "EXPT", "LN", "LOG",
         "MIN", "MAX", "SQR", "SQRT", "TRUNC", "ROUND", "SEL", "MUX", "DEG", "RAD",
         "REAL_TO_DINT", "DINT_TO_REAL", "ANY_TO_DINT", "ANY_TO_REAL", "SIZEOF"],
        ProjectModel.Cmp);

    private static readonly HashSet<string> BlockOpens = new(
        ["IF", "CASE", "FOR", "WHILE", "REPEAT"], ProjectModel.Cmp);
    private static readonly HashSet<string> BlockCloses = new(
        ["END_IF", "END_CASE", "END_FOR", "END_WHILE", "END_REPEAT"], ProjectModel.Cmp);

    public static void Rll(ParsedInstruction instruction, Symbols symbols, Action<ReferenceUse> visit)
    {
        for (var index = 0; index < instruction.Operands.Count; index++)
        {
            var value = instruction.Operands[index];
            if (InstructionCatalog.IsNameOperand(instruction.Mnemonic, index) ||
                InstructionCatalog.IsOption(instruction.Mnemonic, index, value))
                continue;
            var tokens = LogicTokens.Lex(value, _ => 0);
            Walk(value, tokens, 0, tokens.Count, symbols, visit, false,
                instruction.Mnemonic, index, Role(symbols, instruction.Mnemonic, index, false));
        }
    }

    public static void St(IReadOnlyList<StLine> lines, Symbols symbols, Action<ReferenceUse> visit,
        Action<int, string>? syntax, bool bindBooleanNames = false, Action<string>? aoiCall = null)
    {
        if (lines.Count == 0) return;
        var starts = new int[lines.Count];
        var source = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            starts[i] = source.Length;
            source.Append(lines[i].Text).Append('\n');
        }
        int LineAt(int offset)
        {
            var index = Array.BinarySearch(starts, offset);
            return lines[index >= 0 ? index : ~index - 1].Number;
        }
        var text = source.ToString();
        var tokens = LogicTokens.Lex(text, LineAt, syntax);

        if (syntax is not null) CheckBlocks(tokens, syntax);
        Walk(text, tokens, 0, tokens.Count, symbols, visit, true, null, null, 'r',
            bindBooleanNames: bindBooleanNames, aoiCall: aoiCall);
    }

    internal static void GraphOperand(string text, int id, Symbols symbols, Action<ReferenceUse> visit, string kind, char role)
    {
        var tokens = LogicTokens.Lex(text, _ => id);
        Walk(text, tokens, 0, tokens.Count, symbols, visit, false, kind, null, role);
    }

    private static void CheckBlocks(IReadOnlyList<LogicToken> tokens, Action<int, string> syntax)
    {
        var delimiters = new Stack<LogicToken>();
        var blocks = new Stack<LogicToken>();
        foreach (var token in tokens)
        {
            var value = token.Text.ToUpperInvariant();
            if (value is "(" or "[") delimiters.Push(token);
            else if (value is ")" or "]")
            {
                var expected = value == ")" ? "(" : "[";
                if (!delimiters.TryPeek(out var open) || open.Text != expected)
                    syntax(token.Line, $"Unmatched '{value}'.");
                else delimiters.Pop();
            }

            if (!token.Name) continue;
            if (BlockOpens.Contains(value)) blocks.Push(token);
            else if (value is "ELSIF" or "ELSE" or "UNTIL")
            {
                var owner = blocks.TryPeek(out var parent) ? parent.Text.ToUpperInvariant() : null;
                var valid = value switch
                {
                    "ELSIF" => owner == "IF",
                    "ELSE" => owner is "IF" or "CASE",
                    _ => owner == "REPEAT"
                };
                if (!valid) syntax(token.Line, $"Unmatched {value}.");
            }
            else if (BlockCloses.Contains(value))
            {
                if (!blocks.TryPeek(out var block) || !ProjectModel.Cmp.Equals(block.Text, value[4..]))
                    syntax(token.Line, $"Unmatched {value}.");
                else blocks.Pop();
            }
        }
        foreach (var token in delimiters) syntax(token.Line, $"Unclosed '{token.Text}'.");
        foreach (var token in blocks) syntax(token.Line, $"Missing END_{token.Text.ToUpperInvariant()} for {token.Text}.");
    }

    private static void Walk(string source, IReadOnlyList<LogicToken> tokens, int start, int end,
        Symbols symbols, Action<ReferenceUse> visit, bool st, string? mnemonic, int? operandIndex, char role,
        int depth = 0, bool bindBooleanNames = false, Action<string>? aoiCall = null)
    {
        if (depth > 128) return;
        for (var i = start; i < end;)
        {
            var token = tokens[i];
            if (!token.Name || (Reserved.Contains(token.Text) && !(bindBooleanNames &&
                (ProjectModel.Cmp.Equals(token.Text, "TRUE") || ProjectModel.Cmp.Equals(token.Text, "FALSE")))))
            {
                i++;
                continue;
            }
            var pathStart = i;
            var indexes = new List<(int Start, int End)>();
            var path = LogicTokens.ReadPath(source, tokens, ref i, end, indexes);
            var next = i < end ? tokens[i].Text : null;

            // A simple identifier before => is a named formal parameter. Inside a call,
            // the same holds for :=. The expression on its right gets the actual access.
            if (st && (next == "=>" || (operandIndex is not null && pathStart == start && next == ":=")))
            {
                role = next == "=>" ? 'w' : 'r';
                i++;
                continue;
            }

            if (next == "(" && i == pathStart + 1)
            {
                var name = token.Text.ToUpperInvariant();
                var args = Arguments(tokens, i, end, out var after);
                if (aoiCall is not null && symbols.Aoi(name) is not null) aoiCall(name);
                if (!InstructionCatalog.Contains(name) && symbols.Aoi(name) is null && !StFunctions.Contains(name))
                    visit(new(path, mnemonic, operandIndex, role));
                for (var arg = 0; arg < args.Count; arg++)
                {
                    var (argStart, argEnd) = args[arg];
                    if (st && name == "JSR" && arg == 0 && argStart < argEnd)
                    {
                        var target = source[tokens[argStart].Start..tokens[argEnd - 1].End];
                        visit(new(new(target, [], target, tokens[argStart].Line), name, arg, '-', RoutineTarget: true));
                    }
                    if (InstructionCatalog.IsNameOperand(name, arg)) continue;
                    if (argStart < argEnd && InstructionCatalog.IsOption(name, arg,
                            source[tokens[argStart].Start..tokens[argEnd - 1].End])) continue;
                    Walk(source, tokens, argStart, argEnd, symbols, visit, st, name, arg,
                        Role(symbols, name, arg, st), depth + 1, bindBooleanNames, aoiCall);
                }
                i = after;
                continue;
            }

            var whole = pathStart == start && i == end;
            var access = st && operandIndex is null && next == ":=" ? 'w' : whole || st ? role : role == '?' ? '?' : 'r';
            visit(new(path, mnemonic, operandIndex, access, whole));
            foreach (var index in indexes)
                Walk(source, tokens, index.Start, index.End, symbols, visit, st, mnemonic, operandIndex, 'r', depth + 1, bindBooleanNames, aoiCall);
        }
    }

    private static List<(int Start, int End)> Arguments(IReadOnlyList<LogicToken> tokens, int opening, int end,
        out int after)
    {
        var args = new List<(int, int)>();
        var start = opening + 1;
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            var text = tokens[i].Text;
            if (text is "(" or "[") depth++;
            else if (text == ")" && depth == 0)
            {
                if (start != i || args.Count != 0) args.Add((start, i));
                after = i + 1;
                return args;
            }
            else if (text is ")" or "]") depth--;
            else if (text == "," && depth == 0)
            {
                args.Add((start, i));
                start = i + 1;
            }
        }
        if (start < end) args.Add((start, end));
        after = end;
        return args;
    }

    private static char Role(Symbols symbols, string mnemonic, int index, bool st)
    {
        if (symbols.Aoi(mnemonic) is null)
        {
            // In ST a scalar math function's argument is read, even if the same
            // mnemonic also has an RLL output operand.
            if (st && StFunctions.Contains(mnemonic)) return 'r';
            return InstructionCatalog.Role(mnemonic, index);
        }
        if (index == 0) return 'b';
        // The export model does not carry the required/visible pin placement metadata.
        return '?';
    }
}
