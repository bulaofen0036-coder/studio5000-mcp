using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record TagRoutineUsage(string Container, string Routine, int? Index, bool Read, bool Write, bool Unknown);
public sealed record CoilSite(string Scope, string Address, string Container, string Routine, int Rung, string Operand);

/// <summary>全工程扫描一次，保留作用域、别名链和直接读写证据。</summary>
public sealed class ProjectUsage
{
    private readonly Dictionary<string, Dictionary<string, TagRoutineUsage>> uses = new(ProjectModel.Cmp);
    private readonly HashSet<string> referenced = new(ProjectModel.Cmp);
    private readonly Dictionary<string, string> ioTargets = new(ProjectModel.Cmp);
    private readonly HashSet<string> aoiCalls = new(ProjectModel.Cmp);
    private readonly List<CoilSite> coils = [];

    public static IEnumerable<TagDef> Tags(ProjectModel model) =>
        model.ControllerTags.Concat(model.Programs.SelectMany(program => program.Tags));

    public IEnumerable<TagRoutineUsage> For(TagDef tag) =>
        uses.TryGetValue(Key(tag.Scope, tag.Name), out var routines) ? routines.Values : [];

    public bool IsReferenced(TagDef tag) => referenced.Contains(Key(tag.Scope, tag.Name));
    public string? IoTarget(TagDef tag) => ioTargets.GetValueOrDefault(Key(tag.Scope, tag.Name));
    public bool IsAoiCalled(string name) => aoiCalls.Contains(name);
    public IReadOnlyList<CoilSite> Coils => coils;

    private static string Key(string scope, string name) => scope + "/" + name;

    public static ProjectUsage Scan(ProjectModel model)
    {
        var result = new ProjectUsage();
        var symbols = new Symbols(model);
        CrossReference.ScanRoutines(model, symbols, (site, use, index, _, _) =>
        {
            if (use.RoutineTarget) return;
            var binding = symbols.Resolve(use.Path, site.Program?.Name, site.Aoi?.Name);
            for (var current = binding; current is not null; current = current.AliasTarget)
                result.AddUse(current, site.Container, site.Routine.Name, index >= 0 ? index : null, use.Role);

            if (site.Routine.Type == "RLL" && use is { Mnemonic: "OTE", WholeOperand: true, OperandIndex: 0 } &&
                FinalBinding(binding) is { Error: null, Address: { } address } target &&
                StaticAddress(address) is { } canonical)
                result.coils.Add(new(target.Scope, canonical, site.Container, site.Routine.Name, index, use.Path.Text));
        }, name => result.aoiCalls.Add(name));

        foreach (var tag in Tags(model).Where(tag => !string.IsNullOrWhiteSpace(tag.AliasFor)))
        {
            var symbol = tag.Scope == "Controller" ? tag.Name : $"{tag.Scope}.{tag.Name}";
            var binding = Resolve(symbol, symbols);
            for (var target = binding?.AliasTarget; target is not null; target = target.AliasTarget)
                result.AddReference(target);
            if (binding is not null && FinalBinding(binding) is { Error: null, Address: { } address } &&
                IsIoAddress(address))
                result.ioTargets[Key(tag.Scope, tag.Name)] = address;
            else if (IsIoAddress(tag.AliasFor!))
                result.ioTargets[Key(tag.Scope, tag.Name)] = tag.AliasFor!;
        }

        foreach (var task in model.Tasks)
            if (Resolve(task.EventTag, symbols) is { } binding)
                for (var current = binding; current is not null; current = current.AliasTarget)
                    result.AddUse(current, "Task:" + task.Name, "事件触发", null, 'r');

        var controller = model.Doc.Root!.Element("Controller")!;
        foreach (var connection in controller.Elements("ParameterConnections").Elements("ParameterConnection"))
        foreach (var endpoint in new[] { "EndPoint1", "EndPoint2" })
        {
            var name = (string?)connection.Attribute(endpoint);
            if (name?.StartsWith('\\') == true)
            {
                var parts = name.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2) name = $"Program:{parts[0]}.{parts[1]}";
            }
            if (Resolve(name, symbols) is { } binding)
                for (var current = binding; current is not null; current = current.AliasTarget)
                    result.AddUse(current, "Controller", "参数连接", null, '?');
        }
        foreach (var message in controller.Descendants("MessageParameters"))
        foreach (var attribute in new[] { "LocalElement", "DestinationTag" })
        {
            var program = (string?)message.Ancestors("Program").FirstOrDefault()?.Attribute("Name");
            if (Resolve((string?)message.Attribute(attribute), symbols, program) is { } binding)
                for (var current = binding; current is not null; current = current.AliasTarget)
                    result.AddUse(current, program is null ? "Controller" : $"Program:{program}", "MSG 配置", null, '?');
        }
        return result;
    }

    private static Binding? Resolve(string? name, Symbols symbols, string? program = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var tokens = LogicTokens.Lex(name, _ => 0);
        if (tokens.Count == 0 || !tokens[0].Name) return null;
        var i = 0;
        var path = LogicTokens.ReadPath(name, tokens, ref i, tokens.Count, []);
        return i == tokens.Count ? symbols.Resolve(path, program, null) : null;
    }

    private static Binding FinalBinding(Binding binding)
    {
        while (binding.AliasTarget is { } target) binding = target;
        return binding;
    }

    private void AddReference(Binding binding)
    {
        if (binding.Scope.Length > 0) referenced.Add(Key(binding.Scope, binding.Key.Split('.', 2)[0]));
    }

    private void AddUse(Binding binding, string container, string routine, int? index, char role)
    {
        if (binding.Scope.Length == 0) return;
        var key = Key(binding.Scope, binding.Key.Split('.', 2)[0]);
        if (!uses.TryGetValue(key, out var routines)) uses[key] = routines = new(ProjectModel.Cmp);
        var site = Key(container, routine);
        var previous = routines.GetValueOrDefault(site);
        routines[site] = new(container, routine, previous?.Index ?? index,
            previous?.Read == true || role is 'r' or 'b',
            previous?.Write == true || role is 'w' or 'b',
            previous?.Unknown == true || role == '?');
    }

    private static bool IsIoAddress(string address)
    {
        var prefix = address.Split(['.', '['], 2)[0].Split(':');
        return prefix.Length >= 2 && prefix[^1].ToUpperInvariant() is "I" or "O" or "C" or "SI" or "SO" or "S";
    }

    private static string? StaticAddress(string address)
    {
        var tokens = LogicTokens.Lex(address, _ => 0);
        var inIndex = false;
        var canonical = new System.Text.StringBuilder();
        foreach (var token in tokens)
        {
            if (token.Text == "[")
            {
                if (inIndex) return null;
                inIndex = true;
            }
            else if (token.Text == "]") inIndex = false;
            else if (inIndex && token.Text != "," && !token.Text.All(char.IsAsciiDigit)) return null;
            canonical.Append(token.Text.All(char.IsAsciiDigit)
                ? token.Text.TrimStart('0') is { Length: > 0 } digits ? digits : "0"
                : token.Text);
        }
        return inIndex ? null : canonical.ToString();
    }
}
