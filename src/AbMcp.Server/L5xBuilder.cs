// 生成局部导入用的 L5X 片段。实测（V37 / SDK 2.0.861）：
//  - PartialImportFromXmlFileAsync(xPath="Controller") + TargetType="Controller" + 各节点 Use=Context/Target/Delete 通吃标签、程序、例程、任务、UDT；
//  - 梯级只能走 PartialImportRungsFromXmlFileAsync，片段 TargetType="Rung"；
//  - UDT 的 BOOL 成员要先有隐藏 SINT 宿主（宿主写在位成员前面），否则 RxE_NOT_FOUND；
//  - Decorated 数组/结构初值必须写全每个元素和成员，缺元素会被 Logix 导入时整组静默丢弃。
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AbMcp.Analysis;
using AbMcp.Server.Tools;

namespace AbMcp.Server;

public sealed record ProduceInfoSpec(
    int ProduceCount = 1,
    bool ProgrammaticallySendEventTrigger = false,
    bool UnicastPermitted = true,
    double? MinimumRPI = null,
    double? MaximumRPI = null,
    double? DefaultRPI = null);

public sealed record ConsumeInfoSpec(
    string Producer,
    string RemoteTag,
    double RPI = 20.0,
    bool Unicast = true,
    int? RemoteInstance = null);

public sealed record TagSpec(
    string Name,
    string? DataType = null,
    string? Dimensions = null,
    string? Description = null,
    JsonElement? Value = null,
    string? Radix = null,
    bool Constant = false,
    string ExternalAccess = "Read/Write",
    string? AliasFor = null,
    string? TagType = null,
    ProduceInfoSpec? ProduceInfo = null,
    ConsumeInfoSpec? ConsumeInfo = null,
    Dictionary<string, string>? Comments = null);

public sealed record RungSpec(string Text, string? Comment = null);

public sealed record MemberSpec(
    string Name,
    string DataType,
    int Dimension = 0,
    string? Description = null,
    string? Radix = null,
    string ExternalAccess = "Read/Write");

public sealed record DeleteSpec(string Kind, string Name, string? Program = null);

public sealed partial class L5xBuilder(string controller, string softwareRevision)
{
    public const int MaxUdtMembers = 512;

    public static readonly HashSet<string> Scalars = new(StringComparer.OrdinalIgnoreCase)
        { "BOOL", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL" };

    public static readonly HashSet<string> ValidExternalAccess = new(StringComparer.OrdinalIgnoreCase)
        { "Read/Write", "Read Only", "None" };

    public static readonly HashSet<string> ValidRadices = new(StringComparer.OrdinalIgnoreCase)
        { "NullType", "General", "Binary", "Octal", "Decimal", "Hex", "Exponential", "Float", "ASCII", "Unicode", "Date/Time", "Date/Time (ns)" };

    // Tag 子元素严格顺序（L5X 规范）
    static readonly string[] TagChildOrder = ["ConsumeInfo", "ProduceInfo", "AlarmConditions", "Description", "Comments", "EngineeringUnits", "Data"];

    internal XDocument Doc(string targetType, object content, string? targetName = null)
    {
        var root = new XElement("RSLogix5000Content",
            new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", softwareRevision),
            targetName is null ? null : new XAttribute("TargetName", targetName),
            new XAttribute("TargetType", targetType), new XAttribute("ContainsContext", "true"),
            new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", controller), content));
        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root);
    }

    public static void Save(XDocument d, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        d.Save(w);
    }

    internal static XElement Ctx(string name, params object?[] content) => new(name, new XAttribute("Use", "Context"), content);
    public static XElement Cdata(string name, string text) => new(name, new XCData(text));

    public static string NormalizeExternalAccess(string? ea)
    {
        if (string.IsNullOrWhiteSpace(ea)) return "Read/Write";
        var hit = ValidExternalAccess.FirstOrDefault(v => v.Equals(ea.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new UserError($"非法 ExternalAccess「{ea}」，允许：Read/Write / Read Only / None");
    }

    public static string? NormalizeRadix(string? radix)
    {
        if (string.IsNullOrWhiteSpace(radix)) return null;
        var hit = ValidRadices.FirstOrDefault(v => v.Equals(radix.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new UserError($"非法 Radix「{radix}」，允许：{string.Join(" / ", ValidRadices)}");
    }

    /// <summary>按 L5X 规范顺序在 Tag 元素中插入或替换子元素：ConsumeInfo → ProduceInfo → Description → Comments → EngineeringUnits → Data。</summary>
    public static void SetTagChildInOrder(XElement tag, string localName, XElement? child)
    {
        tag.Elements(localName).Remove();
        if (child is null) return;
        int idx = Array.IndexOf(TagChildOrder, localName);
        if (idx < 0) { tag.Add(child); return; }
        XElement? anchor = null;
        for (int i = idx - 1; i >= 0; i--)
        {
            var prev = tag.Elements(TagChildOrder[i]).LastOrDefault();
            if (prev is not null) { anchor = prev; break; }
        }
        if (anchor is not null) anchor.AddAfterSelf(child);
        else tag.AddFirst(child);
    }

    public static XElement BuildProduceInfo(ProduceInfoSpec p)
    {
        if (p.ProduceCount < 1) throw new UserError("ProduceInfo.produceCount 必须 ≥ 1");
        var inv = CultureInfo.InvariantCulture;
        var el = new XElement("ProduceInfo",
            new XAttribute("ProduceCount", p.ProduceCount),
            new XAttribute("ProgrammaticallySendEventTrigger", p.ProgrammaticallySendEventTrigger ? "true" : "false"),
            new XAttribute("UnicastPermitted", p.UnicastPermitted ? "true" : "false"));
        if (p.MinimumRPI is not null) el.Add(new XAttribute("MinimumRPI", p.MinimumRPI.Value.ToString(inv)));
        if (p.MaximumRPI is not null) el.Add(new XAttribute("MaximumRPI", p.MaximumRPI.Value.ToString(inv)));
        if (p.DefaultRPI is not null) el.Add(new XAttribute("DefaultRPI", p.DefaultRPI.Value.ToString(inv)));
        return el;
    }

    public static XElement BuildConsumeInfo(ConsumeInfoSpec c)
    {
        if (string.IsNullOrWhiteSpace(c.Producer)) throw new UserError("ConsumeInfo 缺少 producer（远程控制器/模块名）");
        if (string.IsNullOrWhiteSpace(c.RemoteTag)) throw new UserError("ConsumeInfo 缺少 remoteTag（远程标签名）");
        if (c.RPI <= 0) throw new UserError("ConsumeInfo.rpi 必须 > 0");
        var inv = CultureInfo.InvariantCulture;
        var el = new XElement("ConsumeInfo",
            new XAttribute("Producer", c.Producer.Trim()),
            new XAttribute("RemoteTag", c.RemoteTag.Trim()),
            new XAttribute("RPI", c.RPI.ToString(inv)),
            new XAttribute("Unicast", c.Unicast ? "true" : "false"));
        if (c.RemoteInstance is not null) el.Add(new XAttribute("RemoteInstance", c.RemoteInstance.Value));
        return el;
    }

    public static string NormalizeCommentOperand(string operand)
    {
        var op = operand.Trim();
        if (string.IsNullOrEmpty(op)) throw new UserError("Comment Operand 不能为空");
        return op[0] is '.' or '[' ? op : "." + op;
    }

    public static XElement? BuildCommentsElement(IReadOnlyDictionary<string, string>? comments)
    {
        if (comments is null || comments.Count == 0) return null;
        var items = comments
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrEmpty(kv.Value))
            .Select(kv => new XElement("Comment", new XAttribute("Operand", NormalizeCommentOperand(kv.Key)), new XCData(kv.Value)))
            .ToList();
        return items.Count == 0 ? null : new XElement("Comments", items);
    }

    public static XElement TagElement(TagSpec t, string? use, ProjectModel? model = null)
    {
        var e = new XElement("Tag", use is null ? null : new XAttribute("Use", use), new XAttribute("Name", t.Name));
        var ea = NormalizeExternalAccess(t.ExternalAccess);
        var kind = InferTagType(t);

        if (kind == "Alias")
        {
            e.Add(new XAttribute("TagType", "Alias"), new XAttribute("AliasFor", t.AliasFor!), new XAttribute("ExternalAccess", ea));
            if (t.Description is not null) e.Add(Cdata("Description", t.Description));
            if (BuildCommentsElement(t.Comments) is { } cm) e.Add(cm);
            return e;
        }

        var dt = t.DataType ?? throw new UserError($"标签 {t.Name} 缺 dataType");
        e.Add(new XAttribute("TagType", kind), new XAttribute("DataType", dt));
        var dims = string.IsNullOrWhiteSpace(t.Dimensions) || t.Dimensions.Trim() == "0" ? null : t.Dimensions.Trim();
        if (dims is not null) e.Add(new XAttribute("Dimensions", dims));
        var radix = NormalizeRadix(t.Radix);
        if (radix is not null) e.Add(new XAttribute("Radix", radix));
        e.Add(new XAttribute("Constant", t.Constant ? "true" : "false"), new XAttribute("ExternalAccess", ea));

        // 严格顺序：ConsumeInfo → ProduceInfo → Description → Comments → EngineeringUnits → Data
        if (kind == "Consumed") e.Add(BuildConsumeInfo(t.ConsumeInfo ?? throw new UserError($"Consumed 标签 {t.Name} 缺 consumeInfo")));
        if (kind == "Produced") e.Add(BuildProduceInfo(t.ProduceInfo ?? new ProduceInfoSpec()));
        if (t.Description is not null) e.Add(Cdata("Description", t.Description));
        if (BuildCommentsElement(t.Comments) is { } commentsEl) e.Add(commentsEl);

        if (t.Value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } val)
        {
            if (kind == "Consumed") throw new UserError($"Consumed 标签 {t.Name} 不能设置离线初值");
            var dataEl = BuildDecoratedData(model, dt, dims, val, radix);
            e.Add(dataEl);
        }
        return e;
    }

    public static string InferTagType(TagSpec t)
    {
        if (!string.IsNullOrWhiteSpace(t.TagType))
        {
            var k = t.TagType.Trim();
            if (k.Equals("Base", StringComparison.OrdinalIgnoreCase)) return "Base";
            if (k.Equals("Alias", StringComparison.OrdinalIgnoreCase)) return "Alias";
            if (k.Equals("Produced", StringComparison.OrdinalIgnoreCase)) return "Produced";
            if (k.Equals("Consumed", StringComparison.OrdinalIgnoreCase)) return "Consumed";
            throw new UserError($"非法 tagType「{t.TagType}」，允许：Base / Alias / Produced / Consumed");
        }
        if (t.AliasFor is not null) return "Alias";
        if (t.ConsumeInfo is not null) return "Consumed";
        if (t.ProduceInfo is not null) return "Produced";
        return "Base";
    }

    /// <summary>生成完整 Decorated XML（数组写全每个元素，结构写全每个成员，字符串自动转义）。</summary>
    public static XElement BuildDecoratedData(ProjectModel? model, string dataType, string? dimensions, JsonElement? init, string? radix = null)
    {
        var inner = BuildDecoratedNode(model, dataType, ParseDimensions(dimensions), init, name: null, radix: radix, depth: 0);
        return new XElement("Data", new XAttribute("Format", "Decorated"), inner);
    }

    public static int[] ParseDimensions(string? dimensions)
    {
        if (string.IsNullOrWhiteSpace(dimensions) || dimensions.Trim() == "0") return Array.Empty<int>();
        var parts = dimensions.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        var res = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0)
                throw new UserError($"非法数组维度「{dimensions}」");
            res[i] = n;
        }
        if (res.Length > 3) throw new UserError($"Logix 数组最多 3 维，实际 {res.Length} 维：{dimensions}");
        return res;
    }

    static bool IsStringType(ProjectModel? model, string dataType, out int capacity)
    {
        if (dataType.Equals("STRING", StringComparison.OrdinalIgnoreCase)) { capacity = 82; return true; }
        var dt = model?.FindDataType(dataType);
        if (dt is not null && dt.Family.Equals("StringFamily", StringComparison.OrdinalIgnoreCase))
        {
            var dataMember = dt.Members.FirstOrDefault(x => x.Name.Equals("DATA", StringComparison.OrdinalIgnoreCase));
            capacity = dataMember is not null && dataMember.Dimension > 0 ? dataMember.Dimension : 82;
            return true;
        }
        capacity = 0;
        return false;
    }

    static string EscapeLogixString(string text, int capacity, string dataType)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        // 检查是否含非单字节字符（ASCII/ISO-8859-1 以外会被截断为 '?'）
        foreach (var ch in text)
            if (ch > 0xFF) throw new UserError($"字符串初值含非单字节字符 '{ch}'（U+{(int)ch:X4}），Logix SINT 字符串不支持");
        if (bytes.Length > capacity)
            throw new UserError($"字符串初值长度 {bytes.Length} 超过 {dataType} 容量 {capacity}");
        var sb = new StringBuilder(bytes.Length + 8);
        sb.Append('\'');
        foreach (var b in bytes)
        {
            if (b == 39) sb.Append("$'");
            else if (b == 36) sb.Append("$$");
            else if (b < 32 || b > 126) sb.Append('$').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            else sb.Append((char)b);
        }
        sb.Append('\'');
        return sb.ToString();
    }

    static string FormatScalar(string dataType, JsonElement? init)
    {
        var u = dataType.ToUpperInvariant();
        var inv = CultureInfo.InvariantCulture;
        if (init is null || init.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return u is "REAL" or "LREAL" ? "0.0" : "0";
        var el = init.Value;
        if (u == "BOOL")
        {
            return el.ValueKind switch
            {
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                JsonValueKind.Number => el.GetDouble() != 0 ? "1" : "0",
                JsonValueKind.String => el.GetString()!.Trim().ToLowerInvariant() switch
                {
                    "1" or "true" => "1",
                    "0" or "false" => "0",
                    var s => throw new UserError($"BOOL 初值非法「{s}」（应为 0/1/true/false）")
                },
                _ => throw new UserError($"BOOL 初值类型不对：{el.ValueKind}")
            };
        }
        if (u is "REAL" or "LREAL")
        {
            double d = el.ValueKind switch
            {
                JsonValueKind.Number => el.GetDouble(),
                JsonValueKind.String => double.Parse(el.GetString()!.Trim(), inv),
                _ => throw new UserError($"{u} 初值必须是数字，实际 {el.ValueKind}")
            };
            var s = u == "REAL" ? ((float)d).ToString("G9", inv) : d.ToString("G17", inv);
            if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e')) s += ".0";
            return s;
        }
        // 整数族
        string raw = el.ValueKind switch
        {
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.String => el.GetString()!.Trim(),
            _ => throw new UserError($"{u} 初值必须是整数，实际 {el.ValueKind}")
        };
        return u switch
        {
            "SINT" => sbyte.Parse(raw, inv).ToString(inv),
            "INT" => short.Parse(raw, inv).ToString(inv),
            "DINT" => int.Parse(raw, inv).ToString(inv),
            "LINT" => long.Parse(raw, inv).ToString(inv),
            "USINT" => byte.Parse(raw, inv).ToString(inv),
            "UINT" => ushort.Parse(raw, inv).ToString(inv),
            "UDINT" => uint.Parse(raw, inv).ToString(inv),
            "ULINT" => ulong.Parse(raw, inv).ToString(inv),
            _ => throw new UserError($"未知标量类型 {dataType}")
        };
    }

    static XElement BuildDecoratedNode(ProjectModel? model, string dataType, int[] dims, JsonElement? init, string? name, string? radix, int depth)
    {
        if (depth > 32) throw new UserError($"类型嵌套超过 32 层：{dataType}");
        bool top = name is null;

        // 1) 数组
        if (dims.Length > 0)
        {
            if (init is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined and not JsonValueKind.Array })
                throw new UserError($"数组 {name ?? dataType} 的初值必须是 JSON 数组，实际 {init.Value.ValueKind}");
            var arrTag = top ? "Array" : "ArrayMember";
            var dimStr = string.Join(",", dims);
            var rx = radix ?? DefaultRadix(dataType);
            var arr = new XElement(arrTag,
                top ? null : new XAttribute("Name", name!),
                new XAttribute("DataType", dataType),
                new XAttribute("Dimensions", dimStr),
                rx is null ? null : new XAttribute("Radix", rx));

            bool elemIsScalar = Scalars.Contains(dataType);
            // 按多维索引递归枚举全部元素（行优先，匹配 Logix Decorated 格式）
            void EmitArray(int dimIdx, int[] idxBuf, JsonElement? cur)
            {
                int len = dims[dimIdx];
                if (cur is { ValueKind: JsonValueKind.Array } ca && ca.GetArrayLength() > len)
                    throw new UserError($"数组 {name ?? dataType} 第 {dimIdx + 1} 维初值长度 {ca.GetArrayLength()} 超过声明维度 {len}");
                for (int i = 0; i < len; i++)
                {
                    idxBuf[dimIdx] = i;
                    JsonElement? elemInit = null;
                    if (cur is { ValueKind: JsonValueKind.Array } a && i < a.GetArrayLength()) elemInit = a[i];
                    if (dimIdx < dims.Length - 1)
                    {
                        EmitArray(dimIdx + 1, idxBuf, elemInit);
                    }
                    else
                    {
                        var idxStr = "[" + string.Join(",", idxBuf) + "]";
                        if (elemIsScalar)
                            arr.Add(new XElement("Element", new XAttribute("Index", idxStr), new XAttribute("Value", FormatScalar(dataType, elemInit))));
                        else
                            arr.Add(new XElement("Element", new XAttribute("Index", idxStr),
                                BuildDecoratedNode(model, dataType, Array.Empty<int>(), elemInit, name: null, radix: null, depth: depth + 1)));
                    }
                }
            }
            EmitArray(0, new int[dims.Length], init);
            return arr;
        }

        // 2) 标量
        if (Scalars.Contains(dataType))
        {
            var u = dataType.ToUpperInvariant();
            var rx = radix ?? DefaultRadix(u) ?? "Decimal";
            var val = FormatScalar(u, init);
            return top
                ? new XElement("DataValue", new XAttribute("DataType", u), new XAttribute("Radix", rx), new XAttribute("Value", val))
                : new XElement("DataValueMember", new XAttribute("Name", name!), new XAttribute("DataType", u), new XAttribute("Radix", rx), new XAttribute("Value", val));
        }

        // 3) STRING 与自定义 StringFamily
        if (IsStringType(model, dataType, out var cap))
        {
            string strText = "";
            if (init is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } v)
            {
                if (v.ValueKind == JsonValueKind.String) strText = v.GetString()!;
                else if (v.ValueKind == JsonValueKind.Object)
                {
                    if (v.TryGetProperty("DATA", out var dp) || v.TryGetProperty("data", out dp))
                        strText = dp.ValueKind == JsonValueKind.String ? StripLogixQuotes(dp.GetString()!) : "";
                }
                else throw new UserError($"字符串类型 {dataType} 的初值应为 JSON 字符串，实际 {v.ValueKind}");
            }
            var escaped = EscapeLogixString(strText, cap, dataType);
            var lenVal = Encoding.Latin1.GetByteCount(strText);
            var stTag = top ? "Structure" : "StructureMember";
            return new XElement(stTag,
                top ? null : new XAttribute("Name", name!),
                new XAttribute("DataType", dataType),
                new XElement("DataValueMember", new XAttribute("Name", "LEN"), new XAttribute("DataType", "DINT"), new XAttribute("Radix", "Decimal"), new XAttribute("Value", lenVal)),
                new XElement("DataValueMember", new XAttribute("Name", "DATA"), new XAttribute("DataType", dataType), new XAttribute("Radix", "ASCII"), new XCData(escaped)));
        }

        // 4) UDT 结构体
        var udt = model?.FindDataType(dataType);
        if (udt is not null)
        {
            var map = ReadObjectMap(init, name ?? dataType);
            var visible = udt.Members.Where(x => !x.Hidden).ToList();
            ValidateUnknownKeys(map, visible.Select(x => x.Name), dataType);
            var stTag = top ? "Structure" : "StructureMember";
            var st = new XElement(stTag, top ? null : new XAttribute("Name", name!), new XAttribute("DataType", udt.Name));
            foreach (var mb in visible)
            {
                map.TryGetValue(mb.Name, out var sub);
                var mType = mb.DataType.Equals("BIT", StringComparison.OrdinalIgnoreCase) ? "BOOL" : mb.DataType;
                var mDims = mb.Dimension > 0 ? new[] { mb.Dimension } : Array.Empty<int>();
                st.Add(BuildDecoratedNode(model, mType, mDims, sub, mb.Name, null, depth + 1));
            }
            return st;
        }

        // 5) AOI 实例
        var aoi = model?.FindAoi(dataType);
        if (aoi is not null)
        {
            var map = ReadObjectMap(init, name ?? dataType);
            var nonInOut = aoi.Parameters.Where(p => !string.Equals(p.Usage, "InOut", StringComparison.OrdinalIgnoreCase)).ToList();
            var allowed = nonInOut.Select(p => p.Name).Concat(["EnableIn", "EnableOut"]);
            ValidateUnknownKeys(map, allowed, aoi.Name);
            var stTag = top ? "Structure" : "StructureMember";
            var st = new XElement(stTag, top ? null : new XAttribute("Name", name!), new XAttribute("DataType", aoi.Name));
            if (!nonInOut.Any(p => p.Name.Equals("EnableIn", StringComparison.OrdinalIgnoreCase)))
                st.Add(BuildDecoratedNode(model, "BOOL", Array.Empty<int>(), map.TryGetValue("EnableIn", out var ein) ? ein : null, "EnableIn", null, depth + 1));
            if (!nonInOut.Any(p => p.Name.Equals("EnableOut", StringComparison.OrdinalIgnoreCase)))
                st.Add(BuildDecoratedNode(model, "BOOL", Array.Empty<int>(), map.TryGetValue("EnableOut", out var eout) ? eout : null, "EnableOut", null, depth + 1));
            foreach (var p in nonInOut)
            {
                map.TryGetValue(p.Name, out var sub);
                st.Add(BuildDecoratedNode(model, p.DataType, ParseDimensions(p.Dimensions), sub, p.Name, p.Radix, depth + 1));
            }
            return st;
        }

        // 6) 常用内置结构（TIMER / COUNTER / CONTROL）
        if (BuiltinStructs.TryGetValue(dataType, out var fields))
        {
            var map = ReadObjectMap(init, name ?? dataType);
            ValidateUnknownKeys(map, fields.Select(f => f.name), dataType);
            var stTag = top ? "Structure" : "StructureMember";
            var st = new XElement(stTag, top ? null : new XAttribute("Name", name!), new XAttribute("DataType", dataType.ToUpperInvariant()));
            foreach (var (fn, ft) in fields)
            {
                map.TryGetValue(fn, out var sub);
                st.Add(BuildDecoratedNode(model, ft, Array.Empty<int>(), sub, fn, null, depth + 1));
            }
            return st;
        }

        throw new UserError($"类型 {dataType} 暂不支持生成 Decorated 初值树（仅支持标量/STRING/StringFamily/数组/UDT/AOI/TIMER/COUNTER/CONTROL）");
    }

    static readonly Dictionary<string, (string name, string type)[]> BuiltinStructs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TIMER"] = [("PRE", "DINT"), ("ACC", "DINT"), ("EN", "BOOL"), ("TT", "BOOL"), ("DN", "BOOL")],
        ["COUNTER"] = [("PRE", "DINT"), ("ACC", "DINT"), ("CU", "BOOL"), ("CD", "BOOL"), ("DN", "BOOL"), ("OV", "BOOL"), ("UN", "BOOL")],
        ["CONTROL"] = [("LEN", "DINT"), ("POS", "DINT"), ("EN", "BOOL"), ("EU", "BOOL"), ("DN", "BOOL"), ("EM", "BOOL"), ("ER", "BOOL"), ("UL", "BOOL"), ("IN", "BOOL"), ("FD", "BOOL")],
    };

    static Dictionary<string, JsonElement?> ReadObjectMap(JsonElement? init, string what)
    {
        var map = new Dictionary<string, JsonElement?>(StringComparer.OrdinalIgnoreCase);
        if (init is null || init.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return map;
        if (init.Value.ValueKind != JsonValueKind.Object)
            throw new UserError($"结构体 {what} 的初值必须是 JSON 对象，实际 {init.Value.ValueKind}");
        foreach (var prop in init.Value.EnumerateObject()) map[prop.Name] = prop.Value;
        return map;
    }

    static void ValidateUnknownKeys(Dictionary<string, JsonElement?> map, IEnumerable<string> allowed, string typeName)
    {
        var set = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var bad = map.Keys.Where(k => !set.Contains(k)).ToList();
        if (bad.Count > 0)
            throw new UserError($"类型 {typeName} 中不存在这些成员：{string.Join(", ", bad)}（可用成员：{string.Join(", ", set)}）");
    }

    /// <summary>把 Logix Decorated String 里的单引号和转义还原为普通字符串（用于读取再合并写回）。</summary>
    public static string StripLogixQuotes(string raw)
    {
        var s = raw.Trim();
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') s = s[1..^1];
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '$' && i + 1 < s.Length)
            {
                char n = s[i + 1];
                if (n == '\'') { sb.Append('\''); i++; continue; }
                if (n == '$') { sb.Append('$'); i++; continue; }
                if (n is 'l' or 'L') { sb.Append('\n'); i++; continue; }
                if (n is 'n' or 'N') { sb.Append('\n'); i++; continue; }
                if (n is 'r' or 'R') { sb.Append('\r'); i++; continue; }
                if (n is 't' or 'T') { sb.Append('\t'); i++; continue; }
                if (i + 2 < s.Length && byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    sb.Append((char)b); i += 2; continue;
                }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>控制器标签或程序标签（program 非空）。use = Target（新建/覆盖）。</summary>
    public XDocument Tags(IEnumerable<TagSpec> tags, string? program, ProjectModel? model = null, string use = "Target")
    {
        var list = new XElement("Tags", new XAttribute("Use", "Context"), tags.Select(t => TagElement(t, use, model)));
        return Doc("Controller", program is null ? list :
            Ctx("Programs", Ctx("Program", new XAttribute("Name", program), list)));
    }

    public XDocument Rungs(string program, string routine, IReadOnlyList<RungSpec> rungs)
    {
        var content = Ctx("RLLContent", rungs.Select((r, i) =>
        {
            var e = new XElement("Rung", new XAttribute("Use", "Target"), new XAttribute("Number", i), new XAttribute("Type", "N"));
            if (!string.IsNullOrWhiteSpace(r.Comment)) e.Add(Cdata("Comment", r.Comment!));
            e.Add(Cdata("Text", NormalizeRung(r.Text)));
            return e;
        }));
        return Doc("Rung", Ctx("Programs", Ctx("Program", new XAttribute("Name", program),
            Ctx("Routines", Ctx("Routine", new XAttribute("Name", routine), new XAttribute("Type", "RLL"), content)))));
    }

    public static string NormalizeRung(string text)
    {
        var t = text.Trim();
        return t.EndsWith(';') ? t : t + ";";
    }

    static XElement RoutineElement(string name, string type, string? description, IReadOnlyList<RungSpec>? rungs, IReadOnlyList<string>? stLines, string? use)
    {
        var r = new XElement("Routine", use is null ? null : new XAttribute("Use", use), new XAttribute("Name", name), new XAttribute("Type", type));
        if (description is not null) r.Add(Cdata("Description", description));
        if (type == "RLL")
        {
            var c = new XElement("RLLContent");
            if (rungs is { Count: > 0 })
                c.Add(rungs.Select((g, i) => new XElement("Rung", new XAttribute("Number", i), new XAttribute("Type", "N"),
                    string.IsNullOrWhiteSpace(g.Comment) ? null : Cdata("Comment", g.Comment!), Cdata("Text", NormalizeRung(g.Text)))));
            r.Add(c);
        }
        else if (type == "ST")
        {
            var lines = stLines is { Count: > 0 } ? stLines : new[] { "" };
            r.Add(new XElement("STContent", lines.Select((l, i) => new XElement("Line", new XAttribute("Number", i), new XCData(l)))));
        }
        else if (type == "FBD")
            r.Add(GraphRoutineTools.EmptyFbd());
        else if (type == "SFC")
            r.Add(GraphRoutineTools.EmptySfc());
        return r;
    }

    public XDocument Routine(string program, string name, string type, string? description, IReadOnlyList<RungSpec>? rungs, IReadOnlyList<string>? stLines) =>
        Doc("Controller", Ctx("Programs", Ctx("Program", new XAttribute("Name", program),
            Ctx("Routines", RoutineElement(name, type, description, rungs, stLines, "Target")))));

    public XDocument Program(string name, string mainRoutine, string mainType, string? description, IEnumerable<TagSpec>? tags)
    {
        var p = new XElement("Program", new XAttribute("Use", "Target"), new XAttribute("Name", name),
            new XAttribute("MainRoutineName", mainRoutine), new XAttribute("TestEdits", "false"),
            new XAttribute("Disabled", "false"), new XAttribute("UseAsFolder", "false"));
        if (description is not null) p.Add(Cdata("Description", description));
        p.Add(new XElement("Tags", tags?.Select(t => TagElement(t, null))));
        p.Add(new XElement("Routines", RoutineElement(mainRoutine, mainType, null, null, null, null)));
        return Doc("Controller", Ctx("Programs", p));
    }

    public XDocument Task(string name, string type, string? rate, int priority, int watchdog, IEnumerable<string> programs, string? description)
    {
        var t = new XElement("Task", new XAttribute("Use", "Target"), new XAttribute("Name", name), new XAttribute("Type", type.ToUpperInvariant()));
        if (type.Equals("PERIODIC", StringComparison.OrdinalIgnoreCase)) t.Add(new XAttribute("Rate", rate ?? "10"));
        t.Add(new XAttribute("Priority", priority), new XAttribute("Watchdog", watchdog),
            new XAttribute("DisableUpdateOutputs", "false"), new XAttribute("InhibitTask", "false"));
        if (description is not null) t.Add(Cdata("Description", description));
        if (type.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
            t.Add(new XElement("EventInfo", new XAttribute("EventTrigger", "EVENT Instruction Only"), new XAttribute("EnableTimeout", "false")));
        var progs = programs.ToList();
        if (progs.Count > 0)   // 空的 <ScheduledPrograms/> 会让导入整体回滚（V37 实测）
            t.Add(new XElement("ScheduledPrograms", progs.Select(p => new XElement("ScheduledProgram", new XAttribute("Name", p)))));
        return Doc("Controller", Ctx("Tasks", t));
    }

    /// <summary>自定义长度字符串类型（Family="StringFamily"，LEN DINT + DATA SINT[length] Radix ASCII）。</summary>
    public XDocument StringDataType(string name, int length, string? description)
    {
        if (length < 1 || length > 65535)
            throw new UserError($"字符串长度 {length} 越界（Logix 允许 1..65535）");
        var dt = new XElement("DataType", new XAttribute("Use", "Target"), new XAttribute("Name", name),
            new XAttribute("Family", "StringFamily"), new XAttribute("Class", "User"));
        if (description is not null) dt.Add(Cdata("Description", description));
        dt.Add(new XElement("Members",
            new XElement("Member", new XAttribute("Name", "LEN"), new XAttribute("DataType", "DINT"),
                new XAttribute("Dimension", 0), new XAttribute("Radix", "Decimal"), new XAttribute("Hidden", "false"),
                new XAttribute("ExternalAccess", "Read/Write")),
            new XElement("Member", new XAttribute("Name", "DATA"), new XAttribute("DataType", "SINT"),
                new XAttribute("Dimension", length), new XAttribute("Radix", "ASCII"), new XAttribute("Hidden", "false"),
                new XAttribute("ExternalAccess", "Read/Write"))));
        return Doc("Controller", Ctx("DataTypes", dt));
    }

    /// <summary>UDT。BOOL 成员按 Logix 的方式打包：每 8 个 BOOL 一个隐藏 SINT 宿主，宿主排在这些位成员前面；序号放末尾且总长 ≤ 40。</summary>
    public XDocument DataType(string name, IReadOnlyList<MemberSpec> members, string? description, out int totalMembers, out int hostCount)
    {
        var dt = new XElement("DataType", new XAttribute("Use", "Target"), new XAttribute("Name", name),
            new XAttribute("Family", "NoFamily"), new XAttribute("Class", "User"));
        if (description is not null) dt.Add(Cdata("Description", description));
        var ms = new XElement("Members");
        int bit = 8;
        hostCount = 0;
        totalMembers = 0;
        string hostName = "";
        foreach (var m in members)
        {
            var ea = NormalizeExternalAccess(m.ExternalAccess);
            bool isBool = m.DataType.Equals("BOOL", StringComparison.OrdinalIgnoreCase) && m.Dimension == 0;
            if (isBool)
            {
                if (bit >= 8)
                {
                    // 序号放末尾且总长 ≤ 40，防止长 UDT 名 + ≥10 个宿主时截断撞名
                    var hn = (hostCount++).ToString(CultureInfo.InvariantCulture);
                    var prefix = $"ZZZZZZZZZZ{name}";
                    if (prefix.Length + hn.Length > 40) prefix = prefix[..(40 - hn.Length)];
                    hostName = prefix + hn;
                    ms.Add(new XElement("Member", new XAttribute("Name", hostName), new XAttribute("DataType", "SINT"),
                        new XAttribute("Dimension", 0), new XAttribute("Radix", "Decimal"), new XAttribute("Hidden", "true"),
                        new XAttribute("ExternalAccess", "Read/Write")));
                    totalMembers++;
                    bit = 0;
                }
                var e = new XElement("Member", new XAttribute("Name", m.Name), new XAttribute("DataType", "BIT"),
                    new XAttribute("Dimension", 0), new XAttribute("Radix", "Decimal"), new XAttribute("Hidden", "false"),
                    new XAttribute("Target", hostName), new XAttribute("BitNumber", bit++), new XAttribute("ExternalAccess", ea));
                if (m.Description is not null) e.Add(Cdata("Description", m.Description));
                ms.Add(e);
                totalMembers++;
            }
            else
            {
                bit = 8; // 非 BOOL 成员打断位打包
                var radix = NormalizeRadix(m.Radix) ?? DefaultRadix(m.DataType);
                var e = new XElement("Member", new XAttribute("Name", m.Name), new XAttribute("DataType", m.DataType),
                    new XAttribute("Dimension", m.Dimension), radix is null ? null : new XAttribute("Radix", radix),
                    new XAttribute("Hidden", "false"), new XAttribute("ExternalAccess", ea));
                if (m.Description is not null) e.Add(Cdata("Description", m.Description));
                ms.Add(e);
                totalMembers++;
            }
        }
        if (totalMembers > MaxUdtMembers)
            throw new UserError($"UDT {name} 总成员数（含 {hostCount} 个 BOOL 隐藏 SINT 宿主）为 {totalMembers}，超过 Logix 上限 {MaxUdtMembers}，请拆分为子结构");
        dt.Add(ms);
        return Doc("Controller", Ctx("DataTypes", dt));
    }

    public XDocument DataType(string name, IReadOnlyList<MemberSpec> members, string? description) =>
        DataType(name, members, description, out _, out _);

    public static string? DefaultRadix(string type) => type.ToUpperInvariant() switch
    {
        "REAL" or "LREAL" => "Float",
        "SINT" or "INT" or "DINT" or "LINT" or "USINT" or "UINT" or "UDINT" or "ULINT" or "BOOL" => "Decimal",
        _ => null,
    };

    public XDocument Delete(IEnumerable<DeleteSpec> items)
    {
        var c = new List<XElement>();
        var ctrlTags = new XElement("Tags", new XAttribute("Use", "Context"));
        var programs = new XElement("Programs", new XAttribute("Use", "Context"));
        var tasks = new XElement("Tasks", new XAttribute("Use", "Context"));
        var dts = new XElement("DataTypes", new XAttribute("Use", "Context"));
        var mods = new XElement("Modules", new XAttribute("Use", "Context"));
        var aois = new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"));
        var trends = new XElement("Trends", new XAttribute("Use", "Context"));
        XElement ProgramCtx(string name)
        {
            var p = programs.Elements("Program").FirstOrDefault(x => (string?)x.Attribute("Name") == name && (string?)x.Attribute("Use") == "Context");
            if (p is null) { p = new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", name)); programs.Add(p); }
            return p;
        }
        XElement Child(XElement parent, string name)
        {
            var e = parent.Element(name);
            if (e is null) { e = new XElement(name, new XAttribute("Use", "Context")); parent.Add(e); }
            return e;
        }
        XElement Del(string tag, string name) => new(tag, new XAttribute("Use", "Delete"), new XAttribute("Name", name));
        foreach (var d in items)
        {
            switch (d.Kind.ToLowerInvariant())
            {
                case "tag":
                    if (d.Program is null) ctrlTags.Add(Del("Tag", d.Name));
                    else Child(ProgramCtx(d.Program), "Tags").Add(Del("Tag", d.Name));
                    break;
                case "routine":
                    Child(ProgramCtx(d.Program ?? throw new UserError("删除例程要给 program")), "Routines").Add(Del("Routine", d.Name));
                    break;
                case "program": programs.Add(Del("Program", d.Name)); break;
                case "task": tasks.Add(Del("Task", d.Name)); break;
                case "datatype": dts.Add(Del("DataType", d.Name)); break;
                case "module": mods.Add(Del("Module", d.Name)); break;
                case "aoi": aois.Add(Del("AddOnInstructionDefinition", d.Name)); break;
                case "trend": trends.Add(Del("Trend", d.Name)); break;
                default: throw new UserError($"不支持删除的类型：{d.Kind}（可选 tag/routine/program/task/datatype/aoi/module/trend）");
            }
        }
        // 元素顺序按 L5X 规范：DataTypes, Modules, AOI, Tags, Programs, Tasks
        foreach (var e in new[] { dts, mods, aois, ctrlTags, programs, tasks, trends }) if (e.HasElements) c.Add(e);
        return Doc("Controller", c);
    }
}
