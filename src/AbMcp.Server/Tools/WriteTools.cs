using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class WriteTools
{
    // Control-flow keywords from "System Reserved Keywords", Logix Designer V37 help.
    static readonly HashSet<string> ReservedTagNames = new(
        "IF THEN ELSIF ELSE END_IF CASE OF END_CASE FOR TO BY DO END_FOR WHILE END_WHILE REPEAT UNTIL END_REPEAT RETURN EXIT GOTO".Split(' '),
        StringComparer.OrdinalIgnoreCase);

    internal static void RequireTagName(string name, string label)
    {
        Ops.RequireName(name, label);
        if (ReservedTagNames.Contains(name)) throw new UserError($"{label}「{name}」是 Logix 保留字，请换一个名称。");
    }

    // ---------------- 标签 ----------------
    [McpServerTool(Name = "CreateTags"), Description("""
        批量新建标签（控制器标签，或给 program 建程序标签）。tags 是 JSON 数组，每项：
        {"name":"Motor_Run","dataType":"BOOL","description":"电机运行","value":"0"}；
        可选：dimensions（"10" 或 "2 3"）、radix、constant、externalAccess（Read/Write|Read Only|None）、
        aliasFor（别名目标，会预检目标存在性）、tagType（Base|Alias|Produced|Consumed）、
        produceInfo（{"produceCount":2,"unicastPermitted":true,"programmaticallySendEventTrigger":false}）、
        consumeInfo（{"producer":"RemotePLC","remoteTag":"ProdTag","rpi":20,"unicast":true}）、
        comments（{"Operand":"注释"}，如 {".0":"停止","Speed":"转速"}）。
        value 支持标量、STRING/自定义字符串、数组、UDT 结构、AOI 实例的完整 JSON 初值树（自动生成完整 Decorated XML）。
        已存在的同名标签默认报错，overwrite=true 覆盖（会重置该标签的值）。
        """)]
    public static Task<CallToolResult> CreateTags(Session s,
        [Description("标签 JSON 数组")] string tags,
        [Description("程序名；空=控制器标签")] string? program = null,
        [Description("同名时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(CreateTags), async p =>
    {
        var specs = J.Parse<List<TagSpec>>(tags, "tags");
        if (specs.Count == 0) throw new UserError("tags 为空");
        var m = await s.ModelAsync();
        if (program is not null && m.FindProgram(program) is null) throw new UserError($"没有程序 {program}");
        var dup = specs.GroupBy(t => t.Name, ProjectModel.Cmp).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) throw new UserError($"tags 里重名：{string.Join(", ", dup)}");

        var batchTypes = new Dictionary<string, string>(ProjectModel.Cmp);
        foreach (var t in specs)
            if (t.AliasFor is null && !string.IsNullOrWhiteSpace(t.DataType))
                batchTypes[t.Name] = t.DataType!;

        var existing = new List<string>();
        foreach (var t in specs)
        {
            RequireTagName(t.Name, "标签名");
            var kind = L5xBuilder.InferTagType(t);
            L5xBuilder.NormalizeExternalAccess(t.ExternalAccess);
            L5xBuilder.NormalizeRadix(t.Radix);

            if (kind == "Alias")
            {
                if (string.IsNullOrWhiteSpace(t.AliasFor)) throw new UserError($"别名标签 {t.Name} 缺 aliasFor");
                var aliasErr = CrossReference.ValidateAliasTarget(m, t.AliasFor!, program, batchTypes);
                if (aliasErr is not null) throw new UserError($"标签 {t.Name}：{aliasErr}");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(t.DataType)) throw new UserError($"标签 {t.Name} 缺 dataType");
                if (!IsKnownType(m, t.DataType!)) throw new UserError($"标签 {t.Name} 的数据类型 {t.DataType} 在工程里不存在（UDT 先用 CreateDataType 建，AOI 先导入）");
                if (kind is "Produced" or "Consumed")
                {
                    if (program is not null) throw new UserError($"{kind} 标签 {t.Name} 只能建在控制器作用域（program 必须为空）");
                    if (t.DataType!.Equals("BOOL", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(t.Dimensions))
                        throw new UserError($"{kind} 标签 {t.Name} 不能是标量 BOOL（Logix 要求 DINT/REAL/UDT 等，可包进 UDT）");
                }
            }
            var hit = program is null ? m.FindControllerTag(t.Name) : m.FindProgram(program)!.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, t.Name));
            if (hit is not null) existing.Add(t.Name);
        }
        if (existing.Count > 0 && !overwrite) throw new UserError($"这些标签已存在：{string.Join(", ", existing)}。要覆盖传 overwrite=true（会重置值）。");

        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Tags(specs, program, m), "tags");
        s.MarkChanged("tags", program, null, string.Join(",", specs.Select(t => t.Name)));
        var m2 = await s.ModelAsync();
        var missing = specs.Where(t => (program is null ? m2.FindControllerTag(t.Name) : m2.ResolveTag(program, t.Name)) is null).Select(t => t.Name).ToList();
        if (missing.Count > 0) throw new UserError($"导入报成功但回读找不到：{string.Join(", ", missing)}");
        return new { created = specs.Select(t => t.Name), scope = program ?? "Controller", overwritten = existing, r };
    });

    static readonly HashSet<string> BuiltinTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOOL","SINT","INT","DINT","LINT","USINT","UINT","UDINT","ULINT","REAL","LREAL","STRING","TIMER","COUNTER","CONTROL",
        "MESSAGE","PID","PIDE_AUTOTUNE","ALARM_DIGITAL","ALARM_ANALOG","MOTION_INSTRUCTION","MOTION_GROUP","AXIS_CIP_DRIVE","AXIS_VIRTUAL",
        "COORDINATE_SYSTEM","FBD_TIMER","FBD_COUNTER","FBD_MATH","FBD_BOOLEAN_AND","SELECT","SELECT_ENHANCED","DEADTIME","LEAD_LAG","RAMP_SOAK","SCALE","TOTALIZER",
        "SERIAL_PORT_CONTROL","CAM","CAM_PROFILE","OUTPUT_CAM","OUTPUT_COMPENSATION","DATALOG_INSTRUCTION","CONNECTION_STATUS",
        "AUX_VALVE_CONTROL","MAIN_VALVE_CONTROL","DCI_STOP_TEST","ALMD","ALMA","SFC_STEP","SFC_ACTION","SFC_STOP","PHASE","PHASE_INSTRUCTION","DATE_TIME","Date_Time",
    };
    /// <summary>V37 指令目录里各指令要求的内置结构类型（如 PIDE 的 PID_ENHANCED），并入预检白名单；剔除目录里的已知笔误。</summary>
    static readonly Lazy<HashSet<string>> CatalogTypes = new(() =>
    {
        var bad = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AXIS_SERV0", "AXIS_SERV0_DRIVE", "UNIT32", "UINT32", "I" };
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var x in AbMcp.Analysis.InstructionData.All())
            {
                var st = x["structType"];
                var names = st is System.Text.Json.Nodes.JsonArray a ? a.Select(n => n?.GetValue<string>()) : [st?.GetValue<string>()];
                foreach (var n in names)
                    if (n is { Length: >= 2 } && !bad.Contains(n) && System.Text.RegularExpressions.Regex.IsMatch(n, "^[A-Z][A-Z0-9_]+$")) set.Add(n);
            }
        }
        catch (Exception) { }
        return set;
    });
    static bool IsKnownType(ProjectModel m, string type) =>
        BuiltinTypes.Contains(type) || CatalogTypes.Value.Contains(type) || m.FindDataType(type) is not null || m.FindAoi(type) is not null
        || m.Doc.Descendants("DataType").Any(d => ProjectModel.Cmp.Equals((string?)d.Attribute("Name"), type));

    internal static string TagPath(string name, string? program) => program is null
        ? $"Controller/Tags/Tag[@Name='{name}']"
        : $"Controller/Programs/Program[@Name='{program}']/Tags/Tag[@Name='{name}']";

    [McpServerTool(Name = "SetTagValue"), Description("写标量或 STRING 标签的离线初值（保存进 ACD，下载后生效）。数组元素/结构成员不支持单独写（SDK 限制），整块改用 CreateTags overwrite。")]
    public static Task<CallToolResult> SetTagValue(Session s, [Description("标签名")] string name, [Description("值（BOOL 用 0/1/true/false）")] string value,
        [Description("程序名；空=控制器标签")] string? program = null) => Tool.Run(s, nameof(SetTagValue), async p =>
    {
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(name) : m.FindProgram(program)?.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name)))
            ?? throw new UserError($"找不到标签 {name}");
        if (t.IsArray) throw new UserError("数组标签不能用 SetTagValue 写（SDK 不支持元素级 XPath）");
        var path = TagPath(t.Name, program);
        var inv = CultureInfo.InvariantCulture;
        object readBack;
        switch (t.DataType.ToUpperInvariant())
        {
            case "BOOL": var vt = value.Trim().ToLowerInvariant(); if (vt is not ("0" or "1" or "true" or "false")) throw new UserError("BOOL 只接受 0/1/true/false"); var bv = vt is "1" or "true"; await p!.SetTagValueBOOLAsync(path, OperationMode.Offline, bv); readBack = await p.GetTagValueBOOLAsync(path, OperationMode.Offline); break;
            case "SINT": await p!.SetTagValueSINTAsync(path, OperationMode.Offline, sbyte.Parse(value, inv)); readBack = await p.GetTagValueSINTAsync(path, OperationMode.Offline); break;
            case "INT": await p!.SetTagValueINTAsync(path, OperationMode.Offline, short.Parse(value, inv)); readBack = await p.GetTagValueINTAsync(path, OperationMode.Offline); break;
            case "DINT": await p!.SetTagValueDINTAsync(path, OperationMode.Offline, int.Parse(value, inv)); readBack = await p.GetTagValueDINTAsync(path, OperationMode.Offline); break;
            case "LINT": await p!.SetTagValueLINTAsync(path, OperationMode.Offline, long.Parse(value, inv)); readBack = await p.GetTagValueLINTAsync(path, OperationMode.Offline); break;
            case "USINT": await p!.SetTagValueUSINTAsync(path, OperationMode.Offline, byte.Parse(value, inv)); readBack = await p.GetTagValueUSINTAsync(path, OperationMode.Offline); break;
            case "UINT": await p!.SetTagValueUINTAsync(path, OperationMode.Offline, ushort.Parse(value, inv)); readBack = await p.GetTagValueUINTAsync(path, OperationMode.Offline); break;
            case "UDINT": await p!.SetTagValueUDINTAsync(path, OperationMode.Offline, uint.Parse(value, inv)); readBack = await p.GetTagValueUDINTAsync(path, OperationMode.Offline); break;
            case "ULINT": await p!.SetTagValueULINTAsync(path, OperationMode.Offline, ulong.Parse(value, inv)); readBack = await p.GetTagValueULINTAsync(path, OperationMode.Offline); break;
            case "REAL": await p!.SetTagValueREALAsync(path, OperationMode.Offline, float.Parse(value, inv)); readBack = await p.GetTagValueREALAsync(path, OperationMode.Offline); break;
            case "LREAL": await p!.SetTagValueLREALAsync(path, OperationMode.Offline, double.Parse(value, inv)); readBack = await p.GetTagValueLREALAsync(path, OperationMode.Offline); break;
            case "STRING": await p!.SetTagValueSTRINGAsync(path, OperationMode.Offline, value); readBack = await p.GetTagValueSTRINGAsync(path, OperationMode.Offline); break;
            default: throw new UserError($"{t.DataType} 不是标量/STRING，不能用 SetTagValue 写");
        }
        s.MarkChanged("tagValue", program, null, $"{name}={value}");
        return new { tag = name, dataType = t.DataType, readBack };
    });

    [McpServerTool(Name = "SetTagDescription"), Description("改已有标签的描述（保留值和其他属性：导出→改→覆盖导入）。")]
    public static Task<CallToolResult> SetTagDescription(Session s, [Description("标签名")] string name, [Description("新描述（空串=清除）")] string description,
        [Description("程序名；空=控制器标签")] string? program = null) => Tool.Run(s, nameof(SetTagDescription), async p =>
    {
        var file = s.NewWorkFile("tagx");
        await p!.PartialExportToXmlFileAsync(TagPath(name, program), file);
        var d = XDocument.Load(file);
        var tag = d.Descendants("Tag").First(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), name));
        L5xBuilder.SetTagChildInOrder(tag, "Description", description.Length == 0 ? null : L5xBuilder.Cdata("Description", description));
        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("tagDescription", program, null, name);
        var m = await s.ModelAsync();
        return new { tag = name, description = (program is null ? m.FindControllerTag(name) : m.ResolveTag(program, name))?.Description };
    });

    [McpServerTool(Name = "SetTagStructureValue"), Description("""
        写数组、UDT 结构体、自定义字符串或 AOI 实例标签的离线初值（导出→合并指定成员/元素→生成完整 Decorated XML→覆盖导入→回读核对）。
        value 为 JSON 对象（结构体补丁，如 {"Speed":12.5,"Hist":[1,2,3,4]}）或 JSON 数组（数组补丁，如 [10,20] 或 {"2":99} 按下标改元素）。
        merge=true（默认）保留未指定的成员/元素原值；merge=false 未指定的归零。
        """)]
    public static Task<CallToolResult> SetTagStructureValue(Session s,
        [Description("标签名")] string name,
        [Description("JSON 值或补丁（对象/数组/字符串/数字）")] string value,
        [Description("程序名；空=控制器标签")] string? program = null,
        [Description("true=合并到现有值，false=全量覆盖未写成员归零")] bool merge = true) => Tool.Run(s, nameof(SetTagStructureValue), async p =>
    {
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(name) : m.FindProgram(program)?.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name)))
            ?? throw new UserError($"找不到标签 {name}");
        if (t.TagType.Equals("Alias", StringComparison.OrdinalIgnoreCase)) throw new UserError($"别名标签 {name} 不能直接设初值，请改基标签 {t.AliasFor}");
        if (t.TagType.Equals("Consumed", StringComparison.OrdinalIgnoreCase)) throw new UserError($"Consumed 标签 {name} 不能设离线初值");

        JsonNode patchNode;
        try { patchNode = JsonNode.Parse(value) ?? throw new UserError("value 为空"); }
        catch (JsonException e) { throw new UserError($"value 不是合法 JSON：{e.Message}"); }

        var file = s.NewWorkFile("tagval");
        await p!.PartialExportToXmlFileAsync(TagPath(t.Name, program), file);
        var d = XDocument.Load(file);
        var tagEl = d.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), t.Name));

        JsonNode finalNode = patchNode;
        if (merge)
        {
            var dec = tagEl.Elements("Data").FirstOrDefault(x => (string?)x.Attribute("Format") == "Decorated");
            var existingNode = dec is null ? null : DecoratedToJsonNode(dec.Elements().FirstOrDefault());
            finalNode = existingNode is null ? patchNode : MergeJsonNode(existingNode, patchNode);
        }

        using var doc = JsonDocument.Parse(finalNode.ToJsonString());
        var newDec = L5xBuilder.BuildDecoratedData(m, t.DataType, t.Dimensions, doc.RootElement, t.Radix);

        // 移除所有旧 Data（含 L5K / 裸 Data / Decorated）防冲突，再按规范顺序插回
        tagEl.Elements("Data").Remove();
        L5xBuilder.SetTagChildInOrder(tagEl, "Data", newDec);
        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("tagStructureValue", program, null, t.Name);

        var m2 = await s.ModelAsync();
        var tagEl2 = FindTagElementInModel(m2, t.Name, program);
        return new { tag = t.Name, dataType = t.DataType, dimensions = t.Dimensions, merge, value = tagEl2 is null ? null : ReadTools.DecodeData(tagEl2) };
    });

    static XElement? FindTagElementInModel(ProjectModel m, string name, string? program)
    {
        var c = m.Doc.Root!.Element("Controller")!;
        var parent = program is null ? c.Element("Tags")
            : c.Element("Programs")?.Elements("Program").FirstOrDefault(pp => ProjectModel.Cmp.Equals((string?)pp.Attribute("Name"), program))?.Element("Tags");
        return parent?.Elements("Tag").FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));
    }

    static JsonNode? DecoratedToJsonNode(XElement? e)
    {
        if (e is null) return null;
        switch (e.Name.LocalName)
        {
            case "DataValue":
            case "DataValueMember":
                var v = (string?)e.Attribute("Value");
                return JsonValue.Create(v ?? e.Value);
            case "Array":
            case "ArrayMember":
                var arr = new JsonArray();
                foreach (var el in e.Elements("Element"))
                {
                    var child = el.Elements().FirstOrDefault();
                    arr.Add(child is not null ? DecoratedToJsonNode(child) : JsonValue.Create((string?)el.Attribute("Value") ?? "0"));
                }
                return arr;
            case "Structure":
            case "StructureMember":
                // String 结构（LEN + DATA 且 Radix=ASCII）直接还原为普通字符串
                var dataMb = e.Elements("DataValueMember").FirstOrDefault(x => string.Equals((string?)x.Attribute("Name"), "DATA", StringComparison.OrdinalIgnoreCase) && string.Equals((string?)x.Attribute("Radix"), "ASCII", StringComparison.OrdinalIgnoreCase));
                if (dataMb is not null && e.Elements("DataValueMember").Count() == 2)
                    return JsonValue.Create(L5xBuilder.StripLogixQuotes(dataMb.Value));
                var obj = new JsonObject();
                foreach (var ch in e.Elements())
                {
                    var mn = (string?)ch.Attribute("Name");
                    if (mn is not null) obj[mn] = DecoratedToJsonNode(ch);
                }
                return obj;
            default:
                return JsonValue.Create(e.Value);
        }
    }

    static JsonNode MergeJsonNode(JsonNode existing, JsonNode patch)
    {
        if (existing is JsonObject eo && patch is JsonObject po)
        {
            var res = (JsonObject)eo.DeepClone();
            foreach (var kv in po)
            {
                var matchKey = res.Select(x => x.Key).FirstOrDefault(k => k.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)) ?? kv.Key;
                if (res[matchKey] is JsonNode oldVal && kv.Value is JsonNode newVal)
                    res[matchKey] = MergeJsonNode(oldVal, newVal);
                else
                    res[matchKey] = kv.Value?.DeepClone();
            }
            return res;
        }
        if (existing is JsonArray ea && patch is JsonArray pa)
        {
            var res = (JsonArray)ea.DeepClone();
            for (int i = 0; i < pa.Count; i++)
            {
                if (pa[i] is null) continue;
                if (i < res.Count && res[i] is JsonNode oldItem)
                    res[i] = MergeJsonNode(oldItem, pa[i]!);
                else if (i < res.Count)
                    res[i] = pa[i]!.DeepClone();
                else
                    res.Add(pa[i]!.DeepClone());
            }
            return res;
        }
        if (existing is JsonArray ea2 && patch is JsonObject poIdx && poIdx.All(kv => int.TryParse(kv.Key, out _)))
        {
            var res = (JsonArray)ea2.DeepClone();
            foreach (var kv in poIdx)
            {
                int idx = int.Parse(kv.Key, CultureInfo.InvariantCulture);
                if (idx < 0 || idx >= res.Count) throw new UserError($"数组补丁下标 {idx} 越界（数组长度 {res.Count}）");
                res[idx] = res[idx] is JsonNode oldItem && kv.Value is JsonNode newVal ? MergeJsonNode(oldItem, newVal) : kv.Value?.DeepClone();
            }
            return res;
        }
        return patch.DeepClone();
    }

    [McpServerTool(Name = "UpdateTag"), Description("""
        修改已有标签的属性（导出→原位改→覆盖导入→回读，保留离线初值和未改属性）。
        支持改：aliasFor（仅别名标签，会预检目标存在性）、constant、externalAccess（Read/Write|Read Only|None）、
        radix、description（空串=清除）、produceInfo（JSON 对象）、consumeInfo（JSON 对象）。
        """)]
    public static Task<CallToolResult> UpdateTag(Session s,
        [Description("标签名")] string name,
        [Description("程序名；空=控制器标签")] string? program = null,
        [Description("新别名目标（仅 Alias 标签）")] string? aliasFor = null,
        [Description("是否常量")] bool? constant = null,
        [Description("Read/Write / Read Only / None")] string? externalAccess = null,
        [Description("显示进制，如 Decimal/Hex/Binary/Float")] string? radix = null,
        [Description("新描述；空串=清除")] string? description = null,
        [Description("ProduceInfo JSON（仅 Produced 标签）")] string? produceInfo = null,
        [Description("ConsumeInfo JSON（仅 Consumed 标签）")] string? consumeInfo = null) => Tool.Run(s, nameof(UpdateTag), async p =>
    {
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(name) : m.FindProgram(program)?.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name)))
            ?? throw new UserError($"找不到标签 {name}");

        if (aliasFor is not null)
        {
            if (!t.TagType.Equals("Alias", StringComparison.OrdinalIgnoreCase)) throw new UserError($"标签 {name} 是 {t.TagType}，不能直接设置 aliasFor");
            var err = CrossReference.ValidateAliasTarget(m, aliasFor, program);
            if (err is not null) throw new UserError(err);
        }
        if (externalAccess is not null && t.TagType.Equals("Alias", StringComparison.OrdinalIgnoreCase))
            throw new UserError($"别名标签 {name} 的 ExternalAccess 继承自基标签（{t.AliasFor}），Logix 不支持单独修改，请改基标签或 UDT 成员的 ExternalAccess");
        string? normEa = externalAccess is null ? null : L5xBuilder.NormalizeExternalAccess(externalAccess);
        string? normRadix = radix is null ? null : L5xBuilder.NormalizeRadix(radix);
        ProduceInfoSpec? pSpec = produceInfo is null ? null : J.Parse<ProduceInfoSpec>(produceInfo, "produceInfo");
        ConsumeInfoSpec? cSpec = consumeInfo is null ? null : J.Parse<ConsumeInfoSpec>(consumeInfo, "consumeInfo");
        if (pSpec is not null && !t.TagType.Equals("Produced", StringComparison.OrdinalIgnoreCase)) throw new UserError($"标签 {name} 不是 Produced 标签");
        if (cSpec is not null && !t.TagType.Equals("Consumed", StringComparison.OrdinalIgnoreCase)) throw new UserError($"标签 {name} 不是 Consumed 标签");

        var file = s.NewWorkFile("tagupd");
        await p!.PartialExportToXmlFileAsync(TagPath(t.Name, program), file);
        var d = XDocument.Load(file);
        var tagEl = d.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), t.Name));

        if (aliasFor is not null) tagEl.SetAttributeValue("AliasFor", aliasFor.Trim());
        if (constant is not null) tagEl.SetAttributeValue("Constant", constant.Value ? "true" : "false");
        if (normEa is not null) tagEl.SetAttributeValue("ExternalAccess", normEa);
        if (normRadix is not null) tagEl.SetAttributeValue("Radix", normRadix);
        if (pSpec is not null) L5xBuilder.SetTagChildInOrder(tagEl, "ProduceInfo", L5xBuilder.BuildProduceInfo(pSpec));
        if (cSpec is not null) L5xBuilder.SetTagChildInOrder(tagEl, "ConsumeInfo", L5xBuilder.BuildConsumeInfo(cSpec));
        if (description is not null) L5xBuilder.SetTagChildInOrder(tagEl, "Description", description.Length == 0 ? null : L5xBuilder.Cdata("Description", description));

        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("updateTag", program, null, t.Name);

        var m2 = await s.ModelAsync();
        var t2 = (program is null ? m2.FindControllerTag(t.Name) : m2.FindProgram(program)!.Tags.First(x => ProjectModel.Cmp.Equals(x.Name, t.Name)))!;
        var el2 = FindTagElementInModel(m2, t.Name, program);
        return new
        {
            t2.Name, t2.TagType, t2.DataType, t2.AliasFor, t2.Constant, t2.ExternalAccess, t2.Radix, t2.Description,
            produceInfo = el2?.Element("ProduceInfo")?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
            consumeInfo = el2?.Element("ConsumeInfo")?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
        };
    });

    [McpServerTool(Name = "SetTagMemberComments"), Description("""
        批量设置或清除标签的成员/位注释（<Comments><Comment Operand="...">），保留值和其余属性。
        comments 是 JSON 对象，键为 Operand（如 ".0"、".1"、"Speed"、"[0].Run"），值为注释文本（空串=清除该 Operand 注释）。
        replaceAll=true 时先清空原有全部成员注释再写入。
        """)]
    public static Task<CallToolResult> SetTagMemberComments(Session s,
        [Description("标签名")] string name,
        [Description("Operand → 注释 JSON 对象")] string comments,
        [Description("程序名；空=控制器标签")] string? program = null,
        [Description("是否先清空原有注释")] bool replaceAll = false) => Tool.Run(s, nameof(SetTagMemberComments), async p =>
    {
        var map = J.Parse<Dictionary<string, string>>(comments, "comments");
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(name) : m.FindProgram(program)?.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name)))
            ?? throw new UserError($"找不到标签 {name}");

        var file = s.NewWorkFile("tagcmt");
        await p!.PartialExportToXmlFileAsync(TagPath(t.Name, program), file);
        var d = XDocument.Load(file);
        var tagEl = d.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), t.Name));

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!replaceAll && tagEl.Element("Comments") is { } existing)
            foreach (var c in existing.Elements("Comment"))
                if ((string?)c.Attribute("Operand") is { Length: > 0 } op) merged[op] = c.Value.Trim();

        foreach (var kv in map)
        {
            var op = L5xBuilder.NormalizeCommentOperand(kv.Key);
            if (string.IsNullOrEmpty(kv.Value)) merged.Remove(op);
            else merged[op] = kv.Value;
        }

        L5xBuilder.SetTagChildInOrder(tagEl, "Comments", L5xBuilder.BuildCommentsElement(merged));
        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("tagComments", program, null, t.Name);

        var m2 = await s.ModelAsync();
        var el2 = FindTagElementInModel(m2, t.Name, program);
        var outComments = el2?.Element("Comments")?.Elements("Comment")
            .Where(c => c.Attribute("Operand") is not null)
            .ToDictionary(c => (string)c.Attribute("Operand")!, c => c.Value.Trim()) ?? new Dictionary<string, string>();
        return new { tag = t.Name, count = outComments.Count, comments = outComments };
    });

    // ---------------- UDT 与自定义字符串 ----------------
    [McpServerTool(Name = "CreateStringType"), Description("新建自定义长度字符串类型（DataType Family=StringFamily，LEN DINT + DATA SINT[length] Radix ASCII）。length 范围 1..65535。")]
    public static Task<CallToolResult> CreateStringType(Session s,
        [Description("字符串类型名，如 STR128")] string name,
        [Description("字符容量（1..65535）")] int length,
        [Description("描述")] string? description = null,
        [Description("同名时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(CreateStringType), async _ =>
    {
        Ops.RequireName(name, "字符串类型名");
        if (length < 1 || length > 65535) throw new UserError($"字符串长度 {length} 越界（允许 1..65535）");
        var m = await s.ModelAsync();
        if (m.FindDataType(name) is not null && !overwrite) throw new UserError($"数据类型 {name} 已存在（overwrite=true 覆盖）");
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.StringDataType(name, length, description), "strtype");
        s.MarkChanged("stringType", null, null, $"{name}[{length}]");
        var dt = (await s.ModelAsync()).FindDataType(name) ?? throw new UserError("导入报成功但回读找不到该字符串类型");
        var dataDim = dt.Members.FirstOrDefault(x => x.Name.Equals("DATA", StringComparison.OrdinalIgnoreCase))?.Dimension;
        if (!dt.Family.Equals("StringFamily", StringComparison.OrdinalIgnoreCase) || dataDim != length)
            throw new UserError($"回读不符：Family={dt.Family}，DATA.Dimension={dataDim}（期望 StringFamily / {length}）");
        return new { created = dt.Name, dt.Family, length = dataDim, dt.Description, r };
    });

    [McpServerTool(Name = "CreateDataType"), Description("""
        新建用户数据类型（UDT）。members 是 JSON 数组：[{"name":"Run","dataType":"BOOL","description":"运行"},{"name":"Speed","dataType":"REAL"},{"name":"Hist","dataType":"DINT","dimension":10}]。
        BOOL 成员自动按 Logix 规则打包到隐藏 SINT（序号放末尾，总长≤40）；总成员数（含隐藏宿主）超 512 预检拒绝。同名 UDT 已存在默认报错。
        """)]
    public static Task<CallToolResult> CreateDataType(Session s, [Description("UDT 名")] string name, [Description("成员 JSON 数组")] string members,
        [Description("描述")] string? description = null, bool overwrite = false) => Tool.Run(s, nameof(CreateDataType), async _ =>
    {
        Ops.RequireName(name, "UDT 名");
        var ms = J.Parse<List<MemberSpec>>(members, "members");
        if (ms.Count == 0) throw new UserError("members 为空");
        var dup = ms.GroupBy(x => x.Name, ProjectModel.Cmp).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) throw new UserError($"members 里重名：{string.Join(", ", dup)}");
        var m = await s.ModelAsync();
        foreach (var x in ms) { Ops.RequireName(x.Name, "成员名"); if (!IsKnownType(m, x.DataType)) throw new UserError($"成员 {x.Name} 的类型 {x.DataType} 不存在"); }
        if (m.FindDataType(name) is not null && !overwrite) throw new UserError($"UDT {name} 已存在（overwrite=true 覆盖）");
        var b = await Ops.Builder(s);
        var doc = b.DataType(name, ms, description, out var totalMembers, out var hostCount);
        var r = await Ops.ImportFragment(s, doc, "udt");
        s.MarkChanged("datatype", null, null, name);
        var dt = (await s.ModelAsync()).FindDataType(name) ?? throw new UserError("导入报成功但回读找不到该 UDT");
        return new
        {
            created = name, totalMembers, hiddenHosts = hostCount,
            members = dt.Members.Where(x => !x.Hidden).Select(x => $"{x.Name}:{(x.DataType == "BIT" ? "BOOL" : x.DataType)}{(x.Dimension > 0 ? $"[{x.Dimension}]" : "")}"),
            r,
        };
    });

    [McpServerTool(Name = "UpdateDataType"), Description("""
        修改已有 UDT（导出→增删改成员→检查引用影响→重新打包 BOOL 宿主→覆盖导入→回读）。
        addMembers：新增成员 JSON 数组；updateMembers：按 name 更新已有成员 JSON 数组；removeMembers：要删除的成员名 JSON 数组；description：新描述（空串=清除）。
        若删除成员或改变成员类型/维度，且有标签/其他 UDT 引用该 UDT，默认拒绝并列出影响；force=true 强改。
        """)]
    public static Task<CallToolResult> UpdateDataType(Session s,
        [Description("UDT 名")] string name,
        [Description("新增成员 JSON 数组，可空")] string? addMembers = null,
        [Description("修改成员 JSON 数组（按 name 匹配），可空")] string? updateMembers = null,
        [Description("删除成员名 JSON 数组，可空")] string? removeMembers = null,
        [Description("新描述；空串=清除；null=不变")] string? description = null,
        [Description("有引用时强制修改")] bool force = false) => Tool.Run(s, nameof(UpdateDataType), async _ =>
    {
        var m = await s.ModelAsync();
        var dt = m.FindDataType(name) ?? throw new UserError($"没有 UDT {name}");
        if (dt.Family.Equals("StringFamily", StringComparison.OrdinalIgnoreCase))
            throw new UserError($"{name} 是 StringFamily 字符串类型，请用 CreateStringType(..., overwrite=true) 调整长度");

        var adds = addMembers is null ? new List<MemberSpec>() : J.Parse<List<MemberSpec>>(addMembers, "addMembers");
        var upds = updateMembers is null ? new List<MemberSpec>() : J.Parse<List<MemberSpec>>(updateMembers, "updateMembers");
        var rems = removeMembers is null ? new List<string>() : J.Parse<List<string>>(removeMembers, "removeMembers");

        var current = dt.Members.Where(x => !x.Hidden).Select(x => new MemberSpec(
            x.Name, x.DataType.Equals("BIT", StringComparison.OrdinalIgnoreCase) ? "BOOL" : x.DataType,
            x.Dimension, x.Description, null, x.ExternalAccess ?? "Read/Write")).ToList();

        var breaking = new List<string>();
        foreach (var rn in rems)
        {
            var idx = current.FindIndex(x => ProjectModel.Cmp.Equals(x.Name, rn));
            if (idx < 0) throw new UserError($"UDT {name} 中不存在要删除的成员 {rn}");
            current.RemoveAt(idx);
            breaking.Add($"删除成员 {rn}");
        }
        foreach (var u in upds)
        {
            Ops.RequireName(u.Name, "成员名");
            if (!IsKnownType(m, u.DataType)) throw new UserError($"成员 {u.Name} 的类型 {u.DataType} 不存在");
            var idx = current.FindIndex(x => ProjectModel.Cmp.Equals(x.Name, u.Name));
            if (idx < 0) throw new UserError($"UDT {name} 中不存在要修改的成员 {u.Name}");
            var old = current[idx];
            if (!ProjectModel.Cmp.Equals(old.DataType, u.DataType) || old.Dimension != u.Dimension)
                breaking.Add($"变更成员 {u.Name}: {old.DataType}[{old.Dimension}] → {u.DataType}[{u.Dimension}]");
            current[idx] = u;
        }
        foreach (var a in adds)
        {
            Ops.RequireName(a.Name, "成员名");
            if (!IsKnownType(m, a.DataType)) throw new UserError($"成员 {a.Name} 的类型 {a.DataType} 不存在");
            if (current.Any(x => ProjectModel.Cmp.Equals(x.Name, a.Name))) throw new UserError($"UDT {name} 已存在成员 {a.Name}");
            current.Add(a);
        }
        if (current.Count == 0) throw new UserError($"UDT {name} 至少要保留 1 个成员");

        // 检查引用影响
        var refTags = m.ControllerTags.Concat(m.Programs.SelectMany(pp => pp.Tags))
            .Where(t => ProjectModel.Cmp.Equals(t.DataType, dt.Name)).Select(t => $"{t.Scope}/{t.Name}").ToList();
        var refUdts = m.DataTypes.Where(x => !ProjectModel.Cmp.Equals(x.Name, dt.Name) && x.Members.Any(mm => ProjectModel.Cmp.Equals(mm.DataType, dt.Name)))
            .Select(x => "UDT:" + x.Name).ToList();
        if (breaking.Count > 0 && (refTags.Count > 0 || refUdts.Count > 0) && !force)
            throw new UserError($"UDT {name} 存在破坏性变更（{string.Join("；", breaking)}），且被引用（{string.Join(", ", refTags.Concat(refUdts))}）。确认要改传 force=true。");

        var newDesc = description is null ? dt.Description : (description.Length == 0 ? null : description);
        var b = await Ops.Builder(s);
        var doc = b.DataType(dt.Name, current, newDesc, out var totalMembers, out var hostCount);
        var r = await Ops.ImportFragment(s, doc, "udtupd");
        s.MarkChanged("updateDataType", null, null, dt.Name);
        var dt2 = (await s.ModelAsync()).FindDataType(dt.Name) ?? throw new UserError("更新后回读找不到该 UDT");
        return new
        {
            updated = dt2.Name, totalMembers, hiddenHosts = hostCount, dt2.Description,
            members = dt2.Members.Where(x => !x.Hidden).Select(x => $"{x.Name}:{(x.DataType == "BIT" ? "BOOL" : x.DataType)}{(x.Dimension > 0 ? $"[{x.Dimension}]" : "")}"),
            affectedReferences = breaking.Count > 0 ? refTags.Concat(refUdts).ToList() : null,
            r,
        };
    });

    // ---------------- 程序 / 任务 / 例程 ----------------
    [McpServerTool(Name = "CreateProgram"), Description("新建程序（带一个 0 条梯级的空主例程，WriteRungs mode=append 从第 0 条写起），可选直接排进某个任务。")]
    public static Task<CallToolResult> CreateProgram(Session s, [Description("程序名")] string name,
        [Description("排入的任务名，可空（空=不排程，程序不会执行）")] string? task = null,
        [Description("主例程名")] string mainRoutine = "MainRoutine",
        [Description("主例程类型 RLL/ST")] string mainRoutineType = "RLL",
        [Description("描述")] string? description = null) => Tool.Run(s, nameof(CreateProgram), async p =>
    {
        Ops.RequireName(name, "程序名"); Ops.RequireName(mainRoutine, "例程名");
        var type = mainRoutineType.ToUpperInvariant();
        if (type is not ("RLL" or "ST")) throw new UserError("mainRoutineType 只能是 RLL 或 ST");
        var m = await s.ModelAsync();
        if (m.FindProgram(name) is not null) throw new UserError($"程序 {name} 已存在");
        if (task is not null && !m.Tasks.Any(t => ProjectModel.Cmp.Equals(t.Name, task))) throw new UserError($"没有任务 {task}（先 CreateTask，或 GetProjectOverview 看现有任务）");
        var b = await Ops.Builder(s);
        await Ops.ImportFragment(s, b.Program(name, mainRoutine, type, description, null), "program");
        s.MarkChanged("program", name, mainRoutine, "create");
        object? sched = null;
        if (task is not null) sched = await Schedule(s, task, name, false);
        var m2 = await s.ModelAsync();
        var prog = m2.FindProgram(name) ?? throw new UserError("导入报成功但回读找不到该程序");
        return new { created = name, mainRoutine = prog.MainRoutine, routines = prog.Routines.Select(r => $"{r.Name}({r.Type})"), scheduledIn = task, sched };
    });

    [McpServerTool(Name = "CreateTask"), Description("新建任务。type：PERIODIC（给 rate 毫秒）/ CONTINUOUS（每个控制器只能有一个）/ EVENT。programs 可选 JSON 数组，直接排入。")]
    public static Task<CallToolResult> CreateTask(Session s, [Description("任务名")] string name, [Description("PERIODIC/CONTINUOUS/EVENT")] string type = "PERIODIC",
        [Description("周期 ms（PERIODIC）")] string rate = "10", [Description("优先级 1-15")] int priority = 10, [Description("看门狗 ms")] int watchdog = 500,
        [Description("排入的程序名 JSON 数组，可空")] string? programs = null, string? description = null) => Tool.Run(s, nameof(CreateTask), async _ =>
    {
        Ops.RequireName(name, "任务名");
        var m = await s.ModelAsync();
        if (m.Tasks.Any(t => ProjectModel.Cmp.Equals(t.Name, name))) throw new UserError($"任务 {name} 已存在");
        var progs = programs is null ? new List<string>() : J.Parse<List<string>>(programs, "programs");
        foreach (var pn in progs) if (m.FindProgram(pn) is null) throw new UserError($"没有程序 {pn}");
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Task(name, type, rate, priority, watchdog, progs, description), "task");
        s.MarkChanged("task", null, null, name);
        var t2 = (await s.ModelAsync()).Tasks.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, name)) ?? throw new UserError("导入报成功但回读找不到该任务");
        return new { created = t2.Name, t2.Type, t2.Rate, t2.Priority, programs = t2.ScheduledPrograms, r };
    });

    [McpServerTool(Name = "ScheduleProgram"), Description("把程序排进任务，或 unschedule=true 从任务里移出。保留任务的其他设置（导出→改→覆盖导入）。")]
    public static Task<CallToolResult> ScheduleProgram(Session s, [Description("任务名")] string task, [Description("程序名")] string program, bool unschedule = false) =>
        Tool.Run(s, nameof(ScheduleProgram), async _ => await Schedule(s, task, program, unschedule));

    static async Task<object> Schedule(Session s, string task, string program, bool unschedule)
    {
        var p = s.RequireProject();
        var file = s.NewWorkFile("taskx");
        await p.PartialExportToXmlFileAsync($"Controller/Tasks/Task[@Name='{task}']", file);
        var d = XDocument.Load(file);
        var t = d.Descendants("Task").First();
        var sp = t.Element("ScheduledPrograms");
        if (sp is null) { sp = new XElement("ScheduledPrograms"); t.Add(sp); }
        var exists = sp.Elements("ScheduledProgram").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), program));
        if (unschedule) { if (exists is null) throw new UserError($"{program} 不在任务 {task} 里"); exists.Remove(); if (!sp.HasElements) sp.Remove(); }
        else { if (exists is not null) return new { task, program, already = true }; sp.Add(new XElement("ScheduledProgram", new XAttribute("Name", program))); }
        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("schedule", program, null, (unschedule ? "-" : "+") + task);
        var t2 = (await s.ModelAsync()).Tasks.First(x => ProjectModel.Cmp.Equals(x.Name, task));
        return new { task, programs = t2.ScheduledPrograms };
    }

    [McpServerTool(Name = "CreateRoutine"), Description("在程序里新建例程（RLL/ST/FBD/SFC）。新例程要被 JSR 调用（或设为主例程）才会执行。")]
    public static Task<CallToolResult> CreateRoutine(Session s, [Description("程序名")] string program, [Description("例程名")] string name,
        [Description("RLL / ST / FBD / SFC")] string type = "RLL", string? description = null) => Tool.Run(s, nameof(CreateRoutine), async _ =>
    {
        Ops.RequireName(name, "例程名");
        type = type.ToUpperInvariant();
        if (type is not ("RLL" or "ST" or "FBD" or "SFC")) throw new UserError("type 只能是 RLL/ST/FBD/SFC");
        var m = await s.ModelAsync();
        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
        if (prog.Routines.Any(r => ProjectModel.Cmp.Equals(r.Name, name))) throw new UserError($"例程 {program}/{name} 已存在");
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Routine(program, name, type, description, null, null), "routine", overwrite: false);
        s.MarkChanged("routine", program, name, "create");
        return new { created = $"{program}/{name}", type, r };
    });

    [McpServerTool(Name = "SetProgramMainRoutine"), Description("设置已有程序的主例程（程序每次扫描从主例程开始执行；其他例程靠 JSR 调用）。导出程序→改→覆盖导入，保留其余内容。")]
    public static Task<CallToolResult> SetProgramMainRoutine(Session s, [Description("程序名")] string program, [Description("例程名（必须已存在）")] string routine) =>
        Tool.Run(s, nameof(SetProgramMainRoutine), async p =>
        {
            var m = await s.ModelAsync();
            var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
            var rt = prog.Routines.FirstOrDefault(r => ProjectModel.Cmp.Equals(r.Name, routine)) ?? throw new UserError($"程序 {program} 里没有例程 {routine}");
            var file = s.NewWorkFile("progx");
            await p!.PartialExportToXmlFileAsync($"Controller/Programs/Program[@Name='{program}']", file);
            var d = XDocument.Load(file);
            var pe = d.Descendants("Program").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), program));
            pe.SetAttributeValue("MainRoutineName", rt.Name);
            L5xBuilder.Save(d, file);
            await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
            s.MarkChanged("mainRoutine", program, null, rt.Name);
            var main = (await s.ModelAsync()).FindProgram(program)?.MainRoutine;
            if (!ProjectModel.Cmp.Equals(main, rt.Name)) throw new UserError($"导入报成功但回读主例程仍是 {main}");
            return new { program, mainRoutine = main };
        });

    [McpServerTool(Name = "UpdateTask"), Description("""
        修改已有任务属性（导出→改→覆盖导入→回读）：周期 rate（PERIODIC/EVENT）、优先级 priority（1..15）、看门狗 watchdog（1..2000000 ms）、
        inhibitTask、disableUpdateOutputs、事件触发信息（eventTrigger/eventTag/enableTimeout，仅 EVENT 任务）、
        programs（JSON 数组，按指定顺序重排程序；空数组 [] 移除全部排程并省略 ScheduledPrograms 节点）、description（空串=清除）。
        """)]
    public static Task<CallToolResult> UpdateTask(Session s,
        [Description("任务名")] string name,
        [Description("周期 ms（PERIODIC/EVENT）")] string? rate = null,
        [Description("优先级 1..15")] int? priority = null,
        [Description("看门狗 ms（1..2000000）")] int? watchdog = null,
        [Description("是否禁止任务")] bool? inhibitTask = null,
        [Description("是否禁止输出更新")] bool? disableUpdateOutputs = null,
        [Description("事件触发器（仅 EVENT 任务）")] string? eventTrigger = null,
        [Description("事件触发标签（仅 EVENT 任务，空串=清除）")] string? eventTag = null,
        [Description("事件超时启用（仅 EVENT 任务）")] bool? enableTimeout = null,
        [Description("排入的程序名 JSON 数组（按执行顺序），可空")] string? programs = null,
        [Description("描述（空串=清除）")] string? description = null) => Tool.Run(s, nameof(UpdateTask), async p =>
    {
        var m = await s.ModelAsync();
        var task = m.Tasks.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, name)) ?? throw new UserError($"没有任务 {name}");
        if (priority is < 1 or > 15) throw new UserError($"priority={priority} 越界（允许 1..15）");
        if (watchdog is < 1 or > 2000000) throw new UserError($"watchdog={watchdog} 越界（允许 1..2000000 ms）");
        if (rate is not null)
        {
            if (task.Type.Equals("CONTINUOUS", StringComparison.OrdinalIgnoreCase)) throw new UserError($"CONTINUOUS 任务 {name} 不能设置 rate");
            if (!double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var rv) || rv <= 0) throw new UserError($"非法 rate「{rate}」");
        }
        bool hasEventParam = eventTrigger is not null || eventTag is not null || enableTimeout is not null;
        if (hasEventParam && !task.Type.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
            throw new UserError($"任务 {name} 是 {task.Type}，不能设置 EventInfo 参数");

        List<string>? progs = null;
        if (programs is not null)
        {
            progs = J.Parse<List<string>>(programs, "programs");
            var dup = progs.GroupBy(x => x, ProjectModel.Cmp).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dup.Count > 0) throw new UserError($"programs 里重名：{string.Join(", ", dup)}");
            foreach (var pn in progs) if (m.FindProgram(pn) is null) throw new UserError($"没有程序 {pn}");
        }

        var file = s.NewWorkFile("taskupd");
        await p!.PartialExportToXmlFileAsync($"Controller/Tasks/Task[@Name='{task.Name}']", file);
        var d = XDocument.Load(file);
        var te = d.Descendants("Task").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), task.Name));

        if (rate is not null) te.SetAttributeValue("Rate", rate.Trim());
        if (priority is not null) te.SetAttributeValue("Priority", priority.Value);
        if (watchdog is not null) te.SetAttributeValue("Watchdog", watchdog.Value);
        if (inhibitTask is not null) te.SetAttributeValue("InhibitTask", inhibitTask.Value ? "true" : "false");
        if (disableUpdateOutputs is not null) te.SetAttributeValue("DisableUpdateOutputs", disableUpdateOutputs.Value ? "true" : "false");

        if (description is not null)
        {
            te.Elements("Description").Remove();
            if (description.Length > 0) te.AddFirst(L5xBuilder.Cdata("Description", description));
        }

        if (hasEventParam)
        {
            var ev = te.Element("EventInfo");
            if (ev is null)
            {
                ev = new XElement("EventInfo", new XAttribute("EventTrigger", "EVENT Instruction Only"), new XAttribute("EnableTimeout", "false"));
                var descEl = te.Element("Description");
                if (descEl is not null) descEl.AddAfterSelf(ev); else te.AddFirst(ev);
            }
            if (eventTrigger is not null) ev.SetAttributeValue("EventTrigger", eventTrigger.Trim());
            if (eventTag is not null) ev.SetAttributeValue("EventTag", eventTag.Length == 0 ? null : eventTag.Trim());
            if (enableTimeout is not null) ev.SetAttributeValue("EnableTimeout", enableTimeout.Value ? "true" : "false");
        }

        if (progs is not null)
        {
            te.Elements("ScheduledPrograms").Remove();
            // 空 ScheduledPrograms 节点会导致 SDK 导入整体回滚，必须省略
            if (progs.Count > 0)
                te.Add(new XElement("ScheduledPrograms", progs.Select(pn => new XElement("ScheduledProgram", new XAttribute("Name", pn)))));
        }

        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("updateTask", null, null, task.Name);

        var t2 = (await s.ModelAsync()).Tasks.First(x => ProjectModel.Cmp.Equals(x.Name, task.Name));
        return new
        {
            t2.Name, t2.Type, t2.Rate, t2.Priority, t2.Watchdog,
            t2.InhibitTask, t2.DisableUpdateOutputs, t2.EventTrigger, t2.EventTag, t2.EnableTimeout,
            t2.Description, programs = t2.ScheduledPrograms,
        };
    });

    [McpServerTool(Name = "UpdateProgram"), Description("""
        修改已有程序属性（导出→改→覆盖导入→回读）：mainRoutine、faultRoutine（空串或 clearFaultRoutine=true 清除）、
        disabled、description（空串=清除）、parent（逻辑组织上级程序/文件夹名，空串=清除）、useAsFolder。
        """)]
    public static Task<CallToolResult> UpdateProgram(Session s,
        [Description("程序名")] string name,
        [Description("主例程名（必须已存在）")] string? mainRoutine = null,
        [Description("故障例程名（必须已存在；空串=清除）")] string? faultRoutine = null,
        [Description("true=清除故障例程")] bool clearFaultRoutine = false,
        [Description("是否禁用程序")] bool? disabled = null,
        [Description("描述（空串=清除）")] string? description = null,
        [Description("逻辑组织父级名（空串=清除）")] string? parent = null,
        [Description("是否作为文件夹")] bool? useAsFolder = null) => Tool.Run(s, nameof(UpdateProgram), async p =>
    {
        var m = await s.ModelAsync();
        var prog = m.FindProgram(name) ?? throw new UserError($"没有程序 {name}");
        if (mainRoutine is not null && !prog.Routines.Any(r => ProjectModel.Cmp.Equals(r.Name, mainRoutine)))
            throw new UserError($"程序 {name} 里没有例程 {mainRoutine}");
        if (!clearFaultRoutine && !string.IsNullOrEmpty(faultRoutine) && !prog.Routines.Any(r => ProjectModel.Cmp.Equals(r.Name, faultRoutine)))
            throw new UserError($"程序 {name} 里没有故障例程 {faultRoutine}");
        if (!string.IsNullOrEmpty(parent))
        {
            if (ProjectModel.Cmp.Equals(parent, prog.Name)) throw new UserError("parent 不能指向程序自己");
            if (m.FindProgram(parent) is null) throw new UserError($"找不到父级程序/文件夹 {parent}");
        }

        var file = s.NewWorkFile("progupd");
        await p!.PartialExportToXmlFileAsync($"Controller/Programs/Program[@Name='{prog.Name}']", file);
        var d = XDocument.Load(file);
        var pe = d.Descendants("Program").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), prog.Name));

        if (mainRoutine is not null) pe.SetAttributeValue("MainRoutineName", prog.Routines.First(r => ProjectModel.Cmp.Equals(r.Name, mainRoutine)).Name);
        if (clearFaultRoutine || faultRoutine == "") pe.SetAttributeValue("FaultRoutineName", null);
        else if (faultRoutine is not null) pe.SetAttributeValue("FaultRoutineName", prog.Routines.First(r => ProjectModel.Cmp.Equals(r.Name, faultRoutine)).Name);
        if (disabled is not null) pe.SetAttributeValue("Disabled", disabled.Value ? "true" : "false");
        if (useAsFolder is not null) pe.SetAttributeValue("UseAsFolder", useAsFolder.Value ? "true" : "false");
        if (description is not null)
        {
            pe.Elements("Description").Remove();
            if (description.Length > 0) pe.AddFirst(L5xBuilder.Cdata("Description", description));
        }

        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);

        // Logix 逻辑组织父子关系存在父程序的 <ChildPrograms><ChildProgram Name="..."/> 中，而非子程序的 Parent 属性
        if (parent is not null)
        {
            var oldParent = prog.Parent;
            var newParent = parent.Length == 0 ? null : m.FindProgram(parent)!.Name;
            if (!ProjectModel.Cmp.Equals(oldParent, newParent))
            {
                if (oldParent is not null) await EditChildProgram(s, p, oldParent, prog.Name, remove: true);
                if (newParent is not null) await EditChildProgram(s, p, newParent, prog.Name, remove: false);
            }
        }

        s.MarkChanged("updateProgram", prog.Name, null, "update");

        var p2 = (await s.ModelAsync()).FindProgram(prog.Name) ?? throw new UserError("更新后回读找不到该程序");
        return new { p2.Name, p2.MainRoutine, p2.FaultRoutine, p2.Disabled, p2.UseAsFolder, p2.Parent, p2.Description };
    });

    static async Task EditChildProgram(Session s, LogixProject p, string parentName, string childName, bool remove)
    {
        var file = s.NewWorkFile("progpar");
        await p.PartialExportToXmlFileAsync($"Controller/Programs/Program[@Name='{parentName}']", file);
        var d = XDocument.Load(file);
        var pe = d.Descendants("Program").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), parentName));
        var cp = pe.Element("ChildPrograms");
        if (remove)
        {
            cp?.Elements("ChildProgram").Where(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), childName)).Remove();
            if (cp is not null && !cp.HasElements) cp.Remove();
        }
        else
        {
            if (cp is null) { cp = new XElement("ChildPrograms"); pe.Add(cp); }
            if (!cp.Elements("ChildProgram").Any(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), childName)))
                cp.Add(new XElement("ChildProgram", new XAttribute("Name", childName)));
        }
        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
    }

    // ---------------- 梯级 ----------------
    [McpServerTool(Name = "WriteRungs"), Description("""
        写梯级（RLL 中性文本）。rungs 是 JSON 数组：[{"text":"XIC(Start)OTE(Run);","comment":"启动"}]，也可直接给字符串数组 ["XIC(A)OTE(B);"]。
        mode：append（加到末尾，默认）/ insert（插到 position 之前）/ replace（从 position 起替换 count 条）/ delete（从 position 起删 count 条，rungs 可空）。
        例程不存在且 createRoutine=true 时自动新建 RLL 例程。导入前做语法预检，导入后回读确认。改完记得 VerifyProject。
        """)]
    public static Task<CallToolResult> WriteRungs(Session s, [Description("程序名")] string program, [Description("例程名")] string routine,
        [Description("梯级 JSON 数组")] string? rungs = null,
        [Description("append / insert / replace / delete")] string mode = "append",
        [Description("insert/replace/delete 的起始梯级号（0 起）")] int position = 0,
        [Description("replace/delete 的条数")] int count = 1,
        [Description("例程不存在时自动新建")] bool createRoutine = true) => Tool.Run(s, nameof(WriteRungs), async p =>
    {
        mode = mode.ToLowerInvariant();
        if (mode is not ("append" or "insert" or "replace" or "delete")) throw new UserError("mode 只能是 append / insert / replace / delete");
        if (mode is "replace" or "delete" && count <= 0) throw new UserError("count 必须 ≥ 1");
        if (position < 0) throw new UserError("position 不能为负");
        var specs = ParseRungs(rungs);
        if (mode != "delete" && specs.Count == 0) throw new UserError("rungs 为空");
        var m = await s.ModelAsync();
        // 语法预检（离线解析器），把错误定位到第几条
        var pre = new List<object>();
        var signatures = RungText.AoiSignatures(m);
        var parsed = specs.Select(spec => RungText.Validate(L5xBuilder.NormalizeRung(spec.Text), signatures, RungText.Revision(m))).ToArray();
        for (int i = 0; i < parsed.Length; i++)
        {
            var pr = parsed[i];
            if (pr.Errors.Count > 0) pre.Add(new { index = i, text = specs[i].Text, errors = pr.Errors });
        }
        if (pre.Count > 0) throw new UserError("梯级语法预检没过，未导入：" + J.S(pre));

        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
        var bounds = StaticChecker.CheckRllArrayBounds(m, prog.Name, parsed);
        if (bounds.Count > 0) throw new UserError("梯级数组下标预检没过，未导入：" + J.S(bounds));
        var rt = prog.Routines.FirstOrDefault(r => ProjectModel.Cmp.Equals(r.Name, routine));
        var b = await Ops.Builder(s);
        bool created = false;
        if (rt is null)
        {
            if (!createRoutine) throw new UserError($"例程 {program}/{routine} 不存在");
            if (mode is "replace" or "delete" || (mode == "insert" && position != 0)) throw new UserError($"例程 {program}/{routine} 不存在，{mode} 无从谈起（append 或 position=0 的 insert 才会自动新建）");
            Ops.RequireName(routine, "例程名");
            await Ops.ImportFragment(s, b.Routine(program, routine, "RLL", null, null, null), "routine", overwrite: false);
            s.MarkChanged("routine", program, routine, "create");
            created = true;
        }
        else if (rt.Type != "RLL") throw new UserError($"{program}/{routine} 是 {rt.Type} 例程，不能写梯级");
        var before = created ? 0 : (await Ops.ExportRungs(s, program, routine)).Count;
        uint insertAt, replace;
        switch (mode)
        {
            case "append": insertAt = (uint)before; replace = 0; break;
            case "insert": Check(position, 0, before, "position"); insertAt = (uint)position; replace = 0; break;
            case "replace": Check(position, 0, before - 1, "position"); Check(count, 1, before - position, "count"); insertAt = (uint)position; replace = (uint)count; break;
            case "delete": Check(position, 0, before - 1, "position"); Check(count, 1, before - position, "count"); insertAt = (uint)position; replace = (uint)count; specs = new(); break;
            default: throw new UserError("mode 只能是 append / insert / replace / delete");
        }
        var file = s.NewWorkFile("rungs");
        L5xBuilder.Save(b.Rungs(program, routine, specs), file);
        await p!.PartialImportRungsFromXmlFileAsync(Ops.RoutineXPath(program, routine), insertAt, replace, file, PartialImportOption.AcceptEdits);
        var log = ImportLog.Parse(s.Events.Take());
        s.MarkChanged("rungs", program, routine, $"{mode}@{insertAt}+{specs.Count}-{replace}");
        var after = await Ops.ExportRungs(s, program, routine);
        var expect = before - (int)replace + specs.Count;
        if (after.Count != expect) throw new UserError($"回读梯级数 {after.Count} 与预期 {expect} 不符，请 ReadRoutine 核对");
        var written = after.Skip((int)insertAt).Take(specs.Count).Select(g => new { n = g.Number, text = g.Text, comment = g.Comment });
        return new { routine = $"{program}/{routine}", mode, createdRoutine = created, before, after = after.Count, written, warnings = log.Count == 0 ? null : log };
    });

    static void Check(int v, int min, int max, string what)
    {
        if (v < min || v > max) throw new UserError($"{what}={v} 越界（允许 {min}..{max}）");
    }

    internal static List<RungSpec> ParseRungs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        var t = json.TrimStart();
        if (t.StartsWith("[") && t.Length > 1 && t[1..].TrimStart().StartsWith("\""))
            return J.Parse<List<string>>(json, "rungs").Select(x => new RungSpec(x)).ToList();
        if (!t.StartsWith("[")) return new() { new RungSpec(json) };  // 直接给一条文本
        return J.Parse<List<RungSpec>>(json, "rungs");
    }

    // ---------------- ST ----------------
    [McpServerTool(Name = "WriteStRoutine"), Description("""
        写 ST 例程：用 code 整体替换例程内容（例程不存在就新建）。code 是多行文本，每行一个 Line。
        Logix ST 要点：赋值 :=，语句以 ; 结尾，IF..THEN..ELSIF..ELSE..END_IF;，没有 DINT_TO_REAL 之类转换函数（自动转换），注释 // 或 (* *)。
        导入前做块配对预检，导入后回读。改完记得 VerifyProject。
        """)]
    public static Task<CallToolResult> WriteStRoutine(Session s, [Description("程序名")] string program, [Description("例程名")] string routine,
        [Description("ST 代码（多行）")] string code, [Description("描述")] string? description = null) => Tool.Run(s, nameof(WriteStRoutine), async p =>
    {
        Ops.RequireName(routine, "例程名");
        var m = await s.ModelAsync();
        var prog = m.FindProgram(program) ?? throw new UserError($"没有程序 {program}");
        var rt = prog.Routines.FirstOrDefault(r => ProjectModel.Cmp.Equals(r.Name, routine));
        if (rt is not null && rt.Type != "ST") throw new UserError($"{program}/{routine} 是 {rt.Type} 例程，不能写 ST");
        var lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        while (lines.Count > 1 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        var pre = StPrecheck(lines);
        if (pre.Count > 0) throw new UserError("ST 预检没过，未导入：" + J.S(pre));
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Routine(program, routine, "ST", description ?? rt?.Description, null, lines), "st", overwrite: true);
        s.MarkChanged("st", program, routine, $"{lines.Count} lines");
        var file = s.NewWorkFile("strb");
        await p!.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, routine), file);
        var back = Ops.PickRoutine(XDocument.Load(file), routine).Elements("STContent").Elements("Line").ToList();
        if (back.Count != lines.Count) throw new UserError($"回读 {back.Count} 行，与写入的 {lines.Count} 行不符");
        return new { routine = $"{program}/{routine}", created = rt is null, lines = back.Count, r };
    });

    /// <summary>ST 结构预检：块关键字与括号配对。完整语义检查交给 StaticChecker / Build。</summary>
    internal static List<object> StPrecheck(List<string> lines)
    {
        var errs = new List<object>();
        var stack = new Stack<(string kw, int line)>();
        var open = new Dictionary<string, string> { ["IF"] = "END_IF", ["CASE"] = "END_CASE", ["FOR"] = "END_FOR", ["WHILE"] = "END_WHILE", ["REPEAT"] = "END_REPEAT" };
        int paren = 0; bool inBlockComment = false, inSlashComment = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var text = lines[i];
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < text.Length; k++)
            {
                if (inBlockComment) { if (k + 1 < text.Length && text[k] == '*' && text[k + 1] == ')') { inBlockComment = false; k++; } continue; }
                if (k + 1 < text.Length && text[k] == '(' && text[k + 1] == '*') { inBlockComment = true; k++; continue; }
                if (inSlashComment) { if (k + 1 < text.Length && text[k] == '*' && text[k + 1] == '/') { inSlashComment = false; k++; } continue; }
                if (k + 1 < text.Length && text[k] == '/' && text[k + 1] == '*') { inSlashComment = true; k++; continue; }
                if (k + 1 < text.Length && text[k] == '/' && text[k + 1] == '/') break;
                if (text[k] is '\'' or '"')
                {
                    // 字符串：$ 是转义前缀（$' $$ $N $L 等），跳过下一个字符
                    var q = text[k]; k++;
                    while (k < text.Length && text[k] != q) { if (text[k] == '$') k++; k++; }
                    continue;
                }
                sb.Append(text[k]);
            }
            var clean = sb.ToString();
            foreach (var ch in clean) { if (ch == '(') paren++; else if (ch == ')') paren--; }
            if (paren < 0) { errs.Add(new { line = i, error = "右括号多于左括号" }); paren = 0; }
            foreach (System.Text.RegularExpressions.Match w in System.Text.RegularExpressions.Regex.Matches(clean, @"\b[A-Za-z_][A-Za-z0-9_]*\b"))
            {
                var u = w.Value.ToUpperInvariant();
                if (open.ContainsKey(u)) stack.Push((u, i));
                else if (open.ContainsValue(u))
                {
                    if (stack.Count == 0 || open[stack.Peek().kw] != u) errs.Add(new { line = i, error = $"{u} 没有对应的开头" + (stack.Count > 0 ? $"（当前未闭合的是第 {stack.Peek().line} 行的 {stack.Peek().kw}）" : "") });
                    else stack.Pop();
                }
            }
        }
        foreach (var (kw, line) in stack) errs.Add(new { line, error = $"{kw} 缺少 {open[kw]}" });
        if (paren > 0) errs.Add(new { line = lines.Count - 1, error = $"有 {paren} 个左括号没闭合" });
        if (inBlockComment || inSlashComment) errs.Add(new { line = lines.Count - 1, error = "块注释没闭合" });
        return errs;
    }

    // ---------------- 删除 ----------------
    [McpServerTool(Name = "DeleteComponents"), Description("""
        删除对象。items 是 JSON 数组：[{"kind":"tag","name":"Old_Tag"},{"kind":"tag","name":"Local","program":"P1"},{"kind":"routine","name":"R2","program":"P1"},{"kind":"program","name":"P9"},{"kind":"task","name":"T9"},{"kind":"datatype","name":"U1"},{"kind":"aoi","name":"A1"}]。
        趋势用 {"kind":"trend","name":"Trend1"}。默认先查引用：标签被逻辑用到、例程被 JSR 调或是主例程、UDT 被标签用到时拒绝并列出引用；force=true 强删（之后编译会报错）。
        """)]
    public static Task<CallToolResult> DeleteComponents(Session s, [Description("删除项 JSON 数组")] string items, [Description("忽略引用强删")] bool force = false) => Tool.Run(s, nameof(DeleteComponents), async _ =>
    {
        var specs = J.Parse<List<DeleteSpec>>(items, "items");
        if (specs.Count == 0) throw new UserError("items 为空");
        var m = await s.ModelAsync();
        var blockers = new List<object>();
        foreach (var d in specs)
        {
            switch (d.Kind.ToLowerInvariant())
            {
                case "tag":
                    if ((d.Program is null ? m.FindControllerTag(d.Name) : m.FindProgram(d.Program)?.Tags.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, d.Name))) is null)
                        throw new UserError($"找不到标签 {d.Name}" + (d.Program is null ? "（控制器）" : $"（程序 {d.Program}）"));
                    var uses = CrossReference.FindTagUsages(m, d.Name, d.Program);
                    if (uses.Count > 0) blockers.Add(new { item = d, usedBy = uses.Take(20), total = uses.Count });
                    var aliases = m.ControllerTags.Concat(m.Programs.SelectMany(pp => pp.Tags)).Where(t => t.AliasFor is not null && t.AliasFor.Split('.', '[')[0].Equals(d.Name, StringComparison.OrdinalIgnoreCase)).Select(t => $"{t.Scope}/{t.Name}").ToList();
                    if (aliases.Count > 0) blockers.Add(new { item = d, aliasedBy = aliases });
                    break;
                case "routine":
                    var prog = m.FindProgram(d.Program ?? throw new UserError("删除例程要给 program")) ?? throw new UserError($"没有程序 {d.Program}");
                    if (!prog.Routines.Any(r => ProjectModel.Cmp.Equals(r.Name, d.Name))) throw new UserError($"没有例程 {d.Program}/{d.Name}");
                    if (ProjectModel.Cmp.Equals(prog.MainRoutine, d.Name) || ProjectModel.Cmp.Equals(prog.FaultRoutine, d.Name)) blockers.Add(new { item = d, reason = "它是该程序的主例程/故障例程" });
                    var calls = prog.Routines.SelectMany(r => r.Rungs.Where(g => System.Text.RegularExpressions.Regex.IsMatch(g.Text, $@"\bJSR\(\s*{System.Text.RegularExpressions.Regex.Escape(d.Name)}\s*[,)]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(g => $"{r.Name} 梯级 {g.Number}")).ToList();
                    if (calls.Count > 0) blockers.Add(new { item = d, calledBy = calls });
                    break;
                case "program":
                    if (m.FindProgram(d.Name) is null) throw new UserError($"没有程序 {d.Name}");
                    break;
                case "task":
                    if (!m.Tasks.Any(t => ProjectModel.Cmp.Equals(t.Name, d.Name))) throw new UserError($"没有任务 {d.Name}");
                    break;
                case "datatype":
                    if (m.FindDataType(d.Name) is null) throw new UserError($"没有 UDT {d.Name}");
                    var users = m.ControllerTags.Concat(m.Programs.SelectMany(pp => pp.Tags)).Where(t => ProjectModel.Cmp.Equals(t.DataType, d.Name)).Select(t => $"{t.Scope}/{t.Name}")
                        .Concat(m.DataTypes.Where(x => x.Members.Any(mm => ProjectModel.Cmp.Equals(mm.DataType, d.Name))).Select(x => "UDT " + x.Name)).ToList();
                    if (users.Count > 0) blockers.Add(new { item = d, usedBy = users });
                    break;
                case "aoi":
                    if (m.FindAoi(d.Name) is null) throw new UserError($"没有 AOI {d.Name}");
                    var aoiUsers = m.ControllerTags.Concat(m.Programs.SelectMany(pp => pp.Tags)).Where(t => ProjectModel.Cmp.Equals(t.DataType, d.Name)).Select(t => $"{t.Scope}/{t.Name}").ToList();
                    if (aoiUsers.Count > 0) blockers.Add(new { item = d, usedBy = aoiUsers });
                    break;
                case "trend":
                    if (d.Program is not null) throw new UserError("趋势在控制器作用域，不能指定 program");
                    if (TrendTools.Find(m, d.Name) is null) throw new UserError($"找不到趋势 {d.Name}");
                    break;
                case "module":
                    var mod = m.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, d.Name)) ?? throw new UserError($"没有模块 {d.Name}");
                    if (ProjectModel.Cmp.Equals(mod.Name, "Local")) throw new UserError("不能删除控制器本体 Local 模块");
                    var children = m.Modules.Where(x => !ProjectModel.Cmp.Equals(x.Name, mod.Name) && ProjectModel.Cmp.Equals(x.ParentModule, mod.Name)).Select(x => x.Name).ToList();
                    if (children.Count > 0) blockers.Add(new { item = d, childModules = children });
                    var prefix = IoTools.ComputeModuleTagPrefix(m, mod);
                    var modPrefixes = new[] { mod.Name + ":", prefix + ":" }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var modAliases = m.ControllerTags.Concat(m.Programs.SelectMany(pp => pp.Tags))
                        .Where(t => t.AliasFor is not null && modPrefixes.Any(pf => t.AliasFor.StartsWith(pf, StringComparison.OrdinalIgnoreCase)))
                        .Select(t => $"{t.Scope}/{t.Name} -> {t.AliasFor}").ToList();
                    if (modAliases.Count > 0) blockers.Add(new { item = d, aliasedBy = modAliases });
                    var modLogic = m.Programs.SelectMany(pp => pp.Routines.SelectMany(r =>
                        r.Rungs.Where(g => modPrefixes.Any(pf => g.Text.Contains(pf, StringComparison.OrdinalIgnoreCase))).Select(g => $"{pp.Name}/{r.Name} 梯级 {g.Number}")
                        .Concat(r.Lines.Where(l => modPrefixes.Any(pf => l.Text.Contains(pf, StringComparison.OrdinalIgnoreCase))).Select(l => $"{pp.Name}/{r.Name} 行 {l.Number}")))).ToList();
                    if (modLogic.Count > 0) blockers.Add(new { item = d, usedInLogic = modLogic.Take(20) });
                    break;
                default: throw new UserError($"不支持的 kind：{d.Kind}");
            }
        }
        if (blockers.Count > 0 && !force) throw new UserError("有引用，未删除（确认要删传 force=true，之后需修引用或编译会失败）：" + J.S(blockers));
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Delete(specs), "delete");
        foreach (var d in specs) s.MarkChanged("delete:" + d.Kind, d.Program, d.Kind == "routine" ? d.Name : null, d.Name);
        // 回读确认确实没了
        var m2 = await s.ModelAsync();
        var still = specs.Where(d => d.Kind.ToLowerInvariant() switch
        {
            "tag" => (d.Program is null ? m2.FindControllerTag(d.Name) : m2.FindProgram(d.Program)?.Tags.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, d.Name))) is not null,
            "routine" => m2.FindRoutine(d.Program!, d.Name) is not null,
            "program" => m2.FindProgram(d.Name) is not null,
            "task" => m2.Tasks.Any(t => ProjectModel.Cmp.Equals(t.Name, d.Name)),
            "datatype" => m2.FindDataType(d.Name) is not null,
            "aoi" => m2.FindAoi(d.Name) is not null,
            "module" => m2.Modules.Any(x => ProjectModel.Cmp.Equals(x.Name, d.Name)),
            "trend" => TrendTools.Find(m2, d.Name) is not null,
            _ => false,
        }).ToList();
        if (still.Count > 0) throw new UserError("删除导入报成功但这些对象仍在：" + J.S(still));
        return new { deleted = specs, forced = force && blockers.Count > 0, ignoredReferences = blockers.Count > 0 ? blockers : null, r };
    });

    // ---------------- 通用导入 ----------------
    [McpServerTool(Name = "ImportL5X"), Description("导入现成的 L5X 片段文件（别的工程导出的 UDT/AOI/程序/例程/标签/模块等，或手写的带 Use 属性的片段）。梯级片段请用 WriteRungs。collision：overwrite（默认）/ discard（保留工程里已有的）。")]
    public static Task<CallToolResult> ImportL5X(Session s, [Description("L5X 片段绝对路径")] string file, [Description("overwrite / discard")] string collision = "overwrite",
        [Description("片段没有 Context 时用的目标 XPath，默认按 TargetType 推断")] string? xpath = null) => Tool.Run(s, nameof(ImportL5X), async p =>
    {
        if (!File.Exists(file)) throw new UserError($"文件不存在：{file}");
        var d = XDocument.Load(file);
        var tt = (string?)d.Root?.Attribute("TargetType") ?? "";
        if (tt == "Rung") throw new UserError("这是梯级片段：用 WriteRungs，或 PartialImportRungs 需要的插入位置参数");
        if (tt == "Controller" && (string?)d.Root?.Attribute("ContainsContext") != "true")
            throw new UserError("这是整工程 L5X，不能局部导入：用 OpenProject 打开它");
        var rev = (string?)d.Root?.Attribute("SoftwareRevision");
        if (rev is not null && !rev.StartsWith("37")) throw new UserError($"片段 SoftwareRevision={rev}，本机只有 V37。可把头部改成 37.00 再试（低版本内容一般兼容）。");
        var target = xpath ?? tt switch
        {
            "DataType" => "Controller/DataTypes",
            "AddOnInstructionDefinition" => "Controller/AddOnInstructionDefinitions",
            "Tag" => "Controller/Tags",
            "Program" => "Controller/Programs",
            "Module" => "Controller/Modules",
            "Task" => "Controller/Tasks",
            _ => "Controller",
        };
        await p!.PartialImportFromXmlFileAsync(target, file, collision.Equals("discard", StringComparison.OrdinalIgnoreCase) ? ImportCollisionOptions.DiscardOnColl : ImportCollisionOptions.OverwriteOnColl);
        var log = ImportLog.Parse(s.Events.Take());
        s.MarkChanged("import", null, null, Path.GetFileName(file));
        return new { imported = file, targetType = tt, xpath = target, warnings = log.Count == 0 ? null : log };
    });
}
