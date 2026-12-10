using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace AbMcp.Server.Tools;

internal sealed record PointListRow(int Number, string Name, string Description, string Kind, string Model,
    string Slot, string Channel, string Low, string High, string Unit, string? Error = null);

internal static partial class PointList
{
    private sealed record InputRow(int Number, IReadOnlyDictionary<int, string> Cells, string? Error = null);

    internal static IReadOnlyList<PointListRow> Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            return ReadWorkbook(stream);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true);
        return ReadCsv(reader);
    }

    internal static IReadOnlyList<PointListRow> ReadCsv(TextReader reader)
    {
        var text = reader.ReadToEnd();
        var physicalLines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        using var csv = new TextFieldParser(new StringReader(text));
        csv.SetDelimiters(",");
        csv.HasFieldsEnclosedInQuotes = true;
        var rows = new List<InputRow>();
        while (!csv.EndOfData)
        {
            try
            {
                var number = (int)csv.LineNumber;
                // ReadFields skips blank lines, including before a multiline record at EOF.
                while (number <= physicalLines.Length && string.IsNullOrWhiteSpace(physicalLines[number - 1]))
                    number++;
                if (csv.ReadFields() is { } fields)
                    rows.Add(new(number, fields.Select((value, index) => (value, index)).ToDictionary(cell => cell.index, cell => cell.value)));
            }
            catch (MalformedLineException)
            {
                rows.Add(new((int)csv.ErrorLineNumber, new Dictionary<int, string>(), "CSV 引号或字段格式无效。"));
            }
        }
        return MapRows(rows);
    }

    internal static IReadOnlyList<PointListRow> ReadWorkbook(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        XElement Part(string path)
        {
            using var data = (zip.GetEntry(path) ?? throw new UserError($"xlsx 缺少部件 {path}")).Open();
            return XElement.Load(data);
        }

        var rootRelationships = Part("_rels/.rels");
        var workbookPath = PartPath("", Relationship(rootRelationships, "/officeDocument"));
        var workbook = Part(workbookPath);
        var ns = workbook.Name.Namespace;
        var separator = workbookPath.LastIndexOf('/') + 1;
        var relationships = Part(workbookPath[..separator] + "_rels/" + workbookPath[separator..] + ".rels");
        var firstSheet = workbook.Element(ns + "sheets")?.Elements(ns + "sheet").FirstOrDefault()
            ?? throw new UserError("xlsx 没有工作表。");
        var sheetId = firstSheet.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "id")?.Value
            ?? throw new UserError("xlsx 第一张工作表缺少关系 ID。");
        var worksheet = Part(PartPath(workbookPath, Relationship(relationships, "/worksheet", sheetId)));
        var stringsRelation = relationships.Elements().FirstOrDefault(rel => HasType(rel, "/sharedStrings"));
        var strings = stringsRelation is null ? [] :
            Part(PartPath(workbookPath, stringsRelation)).Elements(ns + "si").Select(ReadRichText).ToArray();
        var sheetData = worksheet.Element(ns + "sheetData") ?? throw new UserError("xlsx 第一张工作表没有数据。");
        var rows = new List<InputRow>();
        var previousRow = 0;
        foreach (var row in sheetData.Elements(ns + "row"))
        {
            var number = (int?)row.Attribute("r") ?? previousRow + 1;
            previousRow = number;
            var values = new Dictionary<int, string>();
            var column = -1;
            string? error = null;
            foreach (var cell in row.Elements(ns + "c"))
            {
                column = cell.Attribute("r") is { } address ? Column(address.Value) : column + 1;
                var value = cell.Element(ns + "v")?.Value ?? "";
                var type = (string?)cell.Attribute("t");
                if (cell.Element(ns + "f") is not null && value.Length == 0 || type == "e")
                    error ??= $"单元格 {cell.Attribute("r")?.Value} 的公式没有有效的计算值。";
                if (type == "s")
                {
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        || index < 0 || index >= strings.Length)
                    {
                        error ??= $"单元格 {cell.Attribute("r")?.Value} 的共享文本索引无效。";
                        continue;
                    }
                    value = strings[index];
                }
                else if (type == "inlineStr" && cell.Element(ns + "is") is { } inline)
                    value = ReadRichText(inline);
                values[column] = value;
            }
            rows.Add(new(number, values, error));
        }
        return MapRows(rows);
    }

    private static bool HasType(XElement relationship, string suffix) =>
        (string?)relationship.Attribute("Type") is { } type && type.EndsWith(suffix, StringComparison.Ordinal);

    private static XElement Relationship(XElement relationships, string type, string? id = null) =>
        relationships.Elements().FirstOrDefault(rel => HasType(rel, type) && (id is null || (string?)rel.Attribute("Id") == id))
        ?? throw new UserError("xlsx 找不到工作簿或首张工作表的关系。");

    private static string PartPath(string source, XElement relationship)
    {
        var origin = new Uri("https://xlsx.invalid/" + source);
        var target = (string?)relationship.Attribute("Target");
        if ((string?)relationship.Attribute("TargetMode") == "External" || string.IsNullOrWhiteSpace(target)
            || !Uri.TryCreate(origin, target, out var path) || path.Scheme != origin.Scheme || path.Host != origin.Host)
            throw new UserError("xlsx 部件必须位于工作簿内部。");
        return Uri.UnescapeDataString(path.AbsolutePath.TrimStart('/'));
    }

    private static string ReadRichText(XElement parent)
    {
        var ns = parent.Name.Namespace;
        return string.Concat(parent.Elements().SelectMany(part => part.Name == ns + "t" ? new[] { part }
            : part.Name == ns + "r" ? part.Elements(ns + "t") : []).Select(part => part.Value));
    }

    private static int Column(string address)
    {
        var index = 0;
        foreach (var c in address.TakeWhile(char.IsAsciiLetter))
        {
            index = index * 26 + char.ToUpperInvariant(c) - 'A' + 1;
            if (index > 16384) break;
        }
        return index is > 0 and <= 16384 ? index - 1 : throw new UserError($"xlsx 单元格地址无效：{address}");
    }

    private static IReadOnlyList<PointListRow> MapRows(IEnumerable<InputRow> input)
    {
        var rows = input.Where(row => row.Error is not null || row.Cells.Values.Any(value => !string.IsNullOrWhiteSpace(value))).ToList();
        if (rows.Count == 0) throw new UserError("点表为空。");
        if (rows[0].Error is { } error) throw new UserError($"点表第 {rows[0].Number} 行：{error}");
        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, value) in rows[0].Cells)
            if (!string.IsNullOrWhiteSpace(value) && !headers.TryAdd(value.Trim(), index))
                throw new UserError($"点表列名重复：{value}");
        var missing = new[] { "位号", "描述", "类型", "槽号", "通道" }.Where(column => !headers.ContainsKey(column)).ToList();
        if (missing.Count > 0) throw new UserError($"点表缺少列：{string.Join("、", missing)}。");
        if (rows.Count == 1) throw new UserError("点表只有表头，没有点位。");
        return rows.Skip(1).Select(row =>
        {
            string Cell(string name) => headers.TryGetValue(name, out var index) && row.Cells.TryGetValue(index, out var value)
                ? value.Trim() : "";
            return new PointListRow(row.Number, Cell("位号"), Cell("描述"), Cell("类型"), Cell("模块型号"),
                Cell("槽号"), Cell("通道"), Cell("量程下限"), Cell("量程上限"), Cell("单位"), row.Error);
        }).ToList();
    }
}
