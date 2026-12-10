using System.Text.Json.Nodes;

namespace AbMcp.Analysis;

/// <summary>V37 authoring evidence, shared with converters as JSON.</summary>
public static class InstructionData
{
    static readonly Lazy<Dictionary<string, JsonObject>> Data = new(Read);
    public static string Source { get; private set; } = "not loaded";

    static Dictionary<string, JsonObject> Read()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "data", "instructions_v37.json");
        Stream stream;
        if (File.Exists(file)) { stream = File.OpenRead(file); Source = file; }
        else
        {
            const string resource = "AbMcp.Analysis.instructions_v37.json";
            stream = typeof(InstructionData).Assembly.GetManifestResourceStream(resource)
                ?? throw new FileNotFoundException("V37 instruction catalog missing: " + file);
            Source = "embedded:" + resource;
        }
        using (stream)
        {
            var rows = JsonNode.Parse(stream) as JsonArray ?? throw new InvalidDataException("Instruction catalog must be an array");
            var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in rows)
            {
                var row = node as JsonObject ?? throw new InvalidDataException("Instruction entry must be an object");
                var name = row["mnemonic"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(name) || !result.TryAdd(name, row))
                    throw new InvalidDataException("Empty or duplicate mnemonic: " + name);
                foreach (var lang in new[] { "RLL", "ST" })
                {
                    var state = row["languages"]?[lang]?["status"]?.GetValue<string>();
                    if (state is not ("pass" or "fail" or "needs-hw" or "not-applicable" or "pending"))
                        throw new InvalidDataException(name + "/" + lang + ": invalid validation status");
                    if (state == "pass" && string.IsNullOrWhiteSpace(row["languages"]?[lang]?["sample"]?["text"]?.GetValue<string>()))
                        throw new InvalidDataException(name + "/" + lang + ": pass without verified sample");
                }
            }
            return result;
        }
    }

    public static bool Contains(string mnemonic) => Data.Value.ContainsKey(mnemonic);
    public static JsonObject? Get(string mnemonic) => Data.Value.TryGetValue(mnemonic.Trim(), out var row) ? (JsonObject)row.DeepClone() : null;
    public static IReadOnlyList<JsonObject> All() => Data.Value.Values.OrderBy(x => x["mnemonic"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
        .Select(x => (JsonObject)x.DeepClone()).ToList();
}
