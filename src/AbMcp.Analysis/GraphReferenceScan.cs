using System.Xml.Linq;

namespace AbMcp.Analysis;

internal sealed record GraphLocation(int Index, int? Sheet, int? Line, string Kind, string Text,
    XObject? Source = null, int SourceOffset = 0);

internal static class GraphReferenceScan
{
    public static void Scan(XElement graph, Symbols symbols, Action<ReferenceUse, GraphLocation> visit,
        Action<string, GraphLocation>? syntax = null, Action<string>? aoiCall = null)
    {
        if (graph.Name == "FBDContent")
        {
            foreach (var sheet in graph.Elements("Sheet"))
            foreach (var element in sheet.Elements())
            {
                var kind = element.Name.LocalName;
                var location = new GraphLocation(Index(element, "ID"), Index(sheet, "Number"), null, kind, "");
                switch (kind)
                {
                    case "IRef": Operand(element, "Operand", 'r', location); break;
                    case "ORef": Operand(element, "Operand", 'w', location); break;
                    case "Block":
                        Operand(element, "Operand", 'b', location);
                        Operand(element, "AutotuneTag", 'b', location);
                        foreach (var array in element.Elements("Array")) Operand(array, "Operand", 'b', location);
                        break;
                    case "AddOnInstruction":
                        if (element.Attribute("Name") is { Value.Length: > 0 } name) aoiCall?.Invoke(name.Value);
                        Operand(element, "Operand", 'b', location);
                        foreach (var parameter in element.Elements("InOutParameter")) Operand(parameter, "Argument", 'b', location);
                        break;
                }
            }
            return;
        }

        foreach (var element in graph.Elements().SelectMany(e => new[] { e }.Concat(e.Elements("Action"))))
        {
            var kind = element.Name.LocalName;
            var location = new GraphLocation(Index(element, "ID"), null, null, kind, "");
            if (kind is "Step" or "Stop" or "Action") Operand(element, "Operand", 'b', location);
            if (kind == "Transition") Operand(element, "Operand", 'w', location);
            if (kind == "Action") Operand(element, "IndicatorTag", 'r', location);
            foreach (var section in element.Elements().Where(e => e.Name != "Action"))
            {
                var nodes = section.Elements("STContent").Elements("Line").ToArray();
                var lines = nodes.Select(l => new StLine(Index(l, "Number"), l.Value)).ToArray();
                if (lines.Length == 0) continue;
                var byNumber = new Dictionary<int, (XElement Node, int Offset)>();
                var offset = 0;
                for (var i = 0; i < lines.Length; i++)
                {
                    byNumber.TryAdd(lines[i].Number, (nodes[i], offset));
                    offset += lines[i].Text.Length + 1;
                }
                GraphLocation At(int line) => location with
                {
                    Line = line, Kind = kind + "/" + section.Name.LocalName,
                    Text = byNumber[line].Node.Value, Source = byNumber[line].Node,
                    SourceOffset = byNumber[line].Offset,
                };
                ReferenceScan.St(lines, symbols, use => visit(use, At(use.Path.NameToken?.Line ?? use.Path.Line)),
                    syntax is null ? null : (line, message) => syntax(message, At(line)), bindBooleanNames: true, aoiCall: aoiCall);
            }
        }

        void Operand(XElement element, string attribute, char role, GraphLocation location)
        {
            if (element.Attribute(attribute) is not { Value.Length: > 0 } source) return;
            var operand = source.Value;
            ReferenceScan.GraphOperand(operand, location.Index, symbols,
                use => visit(use, location with { Text = operand, Source = source }), location.Kind, role);
        }
    }

    private static int Index(XElement node, string name) =>
        int.TryParse((string?)node.Attribute(name), out var id) ? id : -1;
}
