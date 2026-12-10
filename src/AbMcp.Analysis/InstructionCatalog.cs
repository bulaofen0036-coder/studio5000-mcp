namespace AbMcp.Analysis;

internal static class InstructionCatalog
{
    // Names and authoring examples come from the versioned compiler-evidence catalog.
    // Keep the conservative access-role table below: help metadata is not a complete
    // static type checker, and a passing sample does not validate all type combinations.
    public static bool Contains(string name) => InstructionData.Contains(name);

    // Index = operand position. Omitted instructions deliberately have unknown access.
    // RLL timer/counter trailing positions are serialized preset/accumulator pseudo-operands.
    private static readonly Dictionary<string, string> Roles = new(ProjectModel.Cmp)
    {
        ["XIC"] = "r", ["XIO"] = "r", ["OTE"] = "w", ["OTL"] = "w", ["OTU"] = "w",
        ["MOV"] = "rw", ["MOVE"] = "rw", ["CLR"] = "w", ["CPT"] = "wr",
        ["ADD"] = "rrw", ["SUB"] = "rrw", ["MUL"] = "rrw", ["DIV"] = "rrw",
        ["AND"] = "rrw", ["OR"] = "rrw", ["XOR"] = "rrw", ["NOT"] = "rw",
        ["EQU"] = "rr", ["NEQ"] = "rr", ["LES"] = "rr", ["LEQ"] = "rr", ["GRT"] = "rr", ["GEQ"] = "rr",
        ["EQ"] = "rr", ["NE"] = "rr", ["LT"] = "rr", ["LE"] = "rr", ["GT"] = "rr", ["GE"] = "rr",
        ["LIM"] = "rrr", ["LIMIT"] = "rrr", ["CMP"] = "r", ["COP"] = "rwr", ["CPS"] = "rwr", ["FLL"] = "rwr",
        ["TON"] = "brr", ["TOF"] = "brr", ["RTO"] = "brr", ["CTU"] = "brr", ["CTD"] = "brr",
        ["RES"] = "w", ["ONS"] = "b", ["OSR"] = "bw", ["OSF"] = "bw", ["MSG"] = "b", ["ABS"] = "rw", ["NEG"] = "rw",
        ["GSV"] = "---w", ["SSV"] = "---r",
        ["NOP"] = "", ["AFI"] = "", ["TND"] = ""
    };

    public static int? Count(string mnemonic) => Roles.TryGetValue(mnemonic, out var roles) ? roles.Length : null;
    public static char Role(string mnemonic, int index) =>
        Roles.TryGetValue(mnemonic, out var roles) && index < roles.Length ? roles[index] : '?';

    public static bool IsNameOperand(string mnemonic, int index) => mnemonic switch
    {
        "JSR" => index == 0,
        "JMP" or "LBL" or "EVENT" => index == 0,
        "GSV" or "SSV" => index < 3,
        _ => false
    };

    // Named options serialized as unquoted values in certain motion operands.
    public static bool IsOption(string mnemonic, int index, string value) =>
        (mnemonic, index, value.ToUpperInvariant()) is
            ("MDCC", 3, "COMMAND" or "ACTUAL") or
            ("MAM", 5, "UNITS PER SEC" or "% OF MAXIMUM") or
            ("MCPM", 6, "IMMEDIATE FORWARD ONLY" or "IMMEDIATE" or "FORWARD ONLY") or
            ("MCTPO", 5, "FORWARD" or "INVERSE") or
            ("MCS", 2, "COORDINATED TRANSFORM" or "ALL" or "MOVE" or "JOG") or
            ("SWPB", 1, "REVERSE" or "WORD" or "HIGH/LOW" or "HIGHLOW");

    public static string Access(char role) => role switch
    {
        'r' => "read", 'w' => "write", 'b' => "readwrite", _ => "unknown"
    };
}
