namespace AbMcp.Analysis;

internal sealed record LogicRoutine(string Container, ProgramDef? Program, AoiDef? Aoi, RoutineDef Routine);
internal sealed record Binding(string Scope, string Key, string? DataType, string? Error = null,
    Binding? AliasTarget = null, bool IsArray = false, string? Address = null);

internal sealed class Symbols(ProjectModel model)
{
    private readonly Dictionary<string, TagDef> controller = Index(model.ControllerTags, tag => tag.Name);
    private readonly Dictionary<string, Dictionary<string, TagDef>> programs =
        Index(model.Programs, p => p.Name, p => Index(p.Tags, t => t.Name));
    private readonly Dictionary<string, Dictionary<string, TagDef>> aois =
        Index(model.Aois, a => a.Name, a => Index(a.Parameters.Concat(a.LocalTags), t => t.Name));
    private readonly Dictionary<string, AoiDef> instructions = Index(model.Aois, a => a.Name);
    private readonly Dictionary<string, Dictionary<string, MemberDef>> dataTypes =
        Index(model.DataTypes, d => d.Name, d => Index(d.Members, m => m.Name));
    private readonly Dictionary<string, ModuleDef> modules = Index(model.Modules, m => m.Name);
    private readonly Dictionary<string, ModuleDef> localSlots = Index(
        model.Modules.Where(m => m.Address is not null && ProjectModel.Cmp.Equals(m.ParentModule, "Local")),
        m => m.Address!);

    private static readonly Dictionary<string, int> Widths = new(ProjectModel.Cmp)
    {
        ["SINT"] = 8, ["USINT"] = 8, ["BYTE"] = 8, ["INT"] = 16, ["UINT"] = 16, ["WORD"] = 16,
        ["DINT"] = 32, ["UDINT"] = 32, ["DWORD"] = 32, ["LINT"] = 64, ["ULINT"] = 64, ["LWORD"] = 64
    };

    private static readonly Dictionary<string, Dictionary<string, string>> Native = WithExported(new(ProjectModel.Cmp)
    {
        ["TIMER"] = Members(("DINT", "PRE ACC"), ("BOOL", "EN TT DN")),
        ["COUNTER"] = Members(("DINT", "PRE ACC"), ("BOOL", "CU CD DN OV UN")),
        ["CONTROL"] = Members(("DINT", "LEN POS"), ("BOOL", "EN EU DN EM ER UL IN FD")),
        ["STRING"] = Members(("DINT", "LEN"), ("SINT", "DATA")),
        ["MESSAGE"] = Members(("DINT", "FLAGS ERRCODE EXERRCODE REQ_LEN DN_LEN"),
            ("BOOL", "EN EW ST DN ER CO TO EN_CC ERR"), ("STRING", "Path")),
        ["FBD_TIMER"] = Members(("DINT", "PRE ACC"), ("BOOL", "TimerEnable Reset EnableIn EnableOut TT DN")),
        ["FBD_COUNTER"] = Members(("DINT", "PRE ACC"), ("BOOL", "CU CD Reset EnableIn EnableOut DN OV UN")),
    });

    /// <summary>用 V37 导出的内置结构定义覆盖手写表（成员类型带 [n] 的是数组）。</summary>
    private static Dictionary<string, Dictionary<string, string>> WithExported(Dictionary<string, Dictionary<string, string>> table)
    {
        using var stream = typeof(Symbols).Assembly.GetManifestResourceStream("AbMcp.Analysis.builtin_types_v37.json");
        if (stream is null) return table;
        var doc = System.Text.Json.Nodes.JsonNode.Parse(stream) as System.Text.Json.Nodes.JsonObject;
        foreach (var (type, members) in doc ?? [])
            if (members is System.Text.Json.Nodes.JsonObject m)
                table[type] = m.ToDictionary(x => x.Key, x => x.Value!.GetValue<string>(), ProjectModel.Cmp);
        return table;
    }

    private static readonly HashSet<string> Scalars = new(
        ["BOOL", "BIT", "REAL", "LREAL"], ProjectModel.Cmp);
    private static readonly HashSet<string> Status = new(
        ["S:FS", "S:N", "S:Z", "S:V", "S:C", "S:MINOR"], ProjectModel.Cmp);

    public AoiDef? Aoi(string name) => instructions.GetValueOrDefault(name);

    public string? DirectArrayBoundsError(TagPath path, string? program, string? aoi)
    {
        var open = path.Text.IndexOf('[');
        if (open < 0 || !ProjectModel.Cmp.Equals(path.Base, string.Concat(path.Text[..open].Where(c => !char.IsWhiteSpace(c)))))
            return null;
        var close = path.Text.IndexOf(']', open + 1);
        if (close < 0) return null;
        var indexText = path.Text[(open + 1)..close];
        if (indexText.Contains('[')) return null;

        var tag = FindTag(path.Base, program, aoi);
        if (tag?.Dimensions is not { } shape) return null;
        var dimensions = shape.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        var indexes = indexText.Split(',');
        if (indexes.Length != dimensions.Length) return null;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        for (var i = 0; i < indexes.Length; i++)
        {
            if (int.TryParse(dimensions[i], culture, out var length) && length > 0 &&
                long.TryParse(indexes[i], culture, out var index) && (index < 0 || index >= length))
                return $"{path.Text} 第 {i + 1} 维下标 {index} 越界（合法范围 0..{length - 1}）。";
        }
        return null;
    }

    private TagDef? FindTag(string root, string? program, string? aoi)
    {
        if (root.StartsWith("Program:", StringComparison.OrdinalIgnoreCase))
        {
            var dot = root.IndexOf('.');
            return dot < 8 ? null : programs.GetValueOrDefault(root[8..dot])?.GetValueOrDefault(root[(dot + 1)..]);
        }
        if (aoi is not null) return aois.GetValueOrDefault(aoi)?.GetValueOrDefault(root);
        return (program is null ? null : programs.GetValueOrDefault(program)?.GetValueOrDefault(root)) ?? controller.GetValueOrDefault(root);
    }

    public Binding Resolve(TagPath path, string? program, string? aoi, HashSet<string>? aliases = null)
    {
        var root = path.Base;
        if (Status.Contains(root)) return new("System", path.Key, "BOOL");
        var tag = FindTag(root, program, aoi);
        if (tag is null && aoi is not null && (ProjectModel.Cmp.Equals(root, "EnableIn") || ProjectModel.Cmp.Equals(root, "EnableOut")))
            return new("AOI:" + aoi, path.Key, "BOOL");

        if (tag is null)
            return IsModuleTag(root) ? new("Controller", path.Key, null, Address: root + path.Suffix) : Missing(path);

        var key = tag.Name + string.Concat(path.Members.Select(m => "." + m));
        if (tag.AliasFor is not { Length: > 0 } alias)
            return WalkMembers(tag.Scope, key, tag.DataType, path.Members, tag.IsArray) with { Address = tag.Name + path.Suffix };

        aliases ??= new(ProjectModel.Cmp);
        if (!aliases.Add(tag.Scope + "/" + tag.Name)) return new(tag.Scope, key, null, "UNDEFINED_TAG");
        var tokens = LogicTokens.Lex(alias, _ => path.Line);
        if (tokens.Count == 0 || !tokens[0].Name) return new(tag.Scope, key, null);
        var i = 0;
        var target = LogicTokens.ReadPath(alias, tokens, ref i, tokens.Count, []);
        var ownerProgram = tag.Scope.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) ? tag.Scope[8..] : null;
        var ownerAoi = tag.Scope.StartsWith("AOI:", StringComparison.OrdinalIgnoreCase) ? tag.Scope[4..] : null;
        var binding = Resolve(target with { Members = [.. target.Members, .. path.Members], Suffix = target.Suffix + path.Suffix },
            ownerProgram, ownerAoi, aliases);
        return new(tag.Scope, key, binding.DataType, binding.Error, binding);
    }

    private static Binding Missing(TagPath path) => new("", path.Key, null, "UNDEFINED_TAG");

    private Binding WalkMembers(string scope, string key, string? type, IReadOnlyList<string> members, bool isArray = false)
    {
        foreach (var member in members)
        {
            if (string.IsNullOrEmpty(type)) break;
            isArray = false;
            if (dataTypes.TryGetValue(type, out var projectType))
            {
                if (!projectType.TryGetValue(member, out var field))
                    return new(scope, key, null, "UNDEFINED_MEMBER");
                type = field.DataType; isArray = field.Dimension > 0;
            }
            else if (instructions.TryGetValue(type, out var aoi))
            {
                // External access to AOI instances is through declared parameters.
                if (ProjectModel.Cmp.Equals(member, "EnableIn") || ProjectModel.Cmp.Equals(member, "EnableOut"))
                    type = "BOOL";
                else
                {
                    var parameter = aoi.Parameters.FirstOrDefault(p => ProjectModel.Cmp.Equals(p.Name, member));
                    if (parameter is null) return new(scope, key, null, "UNDEFINED_MEMBER");
                    // InOut 是引用、不在实例里：外部经实例访问编译报 RxCMP_E_OPERAND_INVALIDMEMSPEC
                    if (ProjectModel.Cmp.Equals(parameter.Usage, "InOut")) return new(scope, key, null, "AOI_INOUT_EXTERNAL");
                    type = parameter.DataType; isArray = parameter.IsArray;
                }
            }
            else if (Native.TryGetValue(type, out var nativeType))
            {
                if (!nativeType.TryGetValue(member, out var memberType)) return new(scope, key, null, "UNDEFINED_MEMBER");
                var bracket = memberType.IndexOf('[');
                type = bracket < 0 ? memberType : memberType[..bracket]; isArray = bracket >= 0;
            }
            else if (Widths.TryGetValue(type, out var width))
            {
                if (!int.TryParse(member, out var bit) || bit < 0 || bit >= width)
                    return new(scope, key, null, "UNDEFINED_MEMBER");
                type = "BOOL";
            }
            else if (Scalars.Contains(type)) return new(scope, key, null, "UNDEFINED_MEMBER");
            else
            {
                // Device-generated and less common native structures are opaque to this model.
                type = null;
            }
        }
        return new(scope, key, type, IsArray: isArray);
    }

    private bool IsModuleTag(string root)
    {
        var parts = root.Split(':');
        if (parts.Length is not (2 or 3)) return false;
        var suffix = parts[^1].ToUpperInvariant();
        if (suffix is not ("I" or "O" or "C" or "SI" or "SO" or "S")) return false;
        if (parts.Length == 3 && ProjectModel.Cmp.Equals(parts[0], "Local"))
            return localSlots.ContainsKey(parts[1]);
        // 远程框架：适配器名:槽号:I（5069-AEN2TR / 1734-AENT 等适配器下的模块）
        if (parts.Length == 3)
            return model.Modules.Any(m => ProjectModel.Cmp.Equals(m.ParentModule, parts[0]) && m.Address == parts[1]);
        return parts.Length == 2 && modules.ContainsKey(parts[0]);
    }

    private static Dictionary<string, T> Index<T>(IEnumerable<T> values, Func<T, string> key) =>
        Index(values, key, value => value);

    private static Dictionary<string, TValue> Index<T, TValue>(IEnumerable<T> values, Func<T, string> key,
        Func<T, TValue> convert)
    {
        var result = new Dictionary<string, TValue>(ProjectModel.Cmp);
        foreach (var value in values) result.TryAdd(key(value), convert(value));
        return result;
    }

    private static Dictionary<string, string> Members(params (string Type, string Names)[] groups) =>
        groups.SelectMany(g => g.Names.Split(' ').Select(name => (name, g.Type)))
            .ToDictionary(pair => pair.name, pair => pair.Type, ProjectModel.Cmp);
}
