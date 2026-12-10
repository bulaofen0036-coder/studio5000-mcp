using System.Text.Json;
using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server;

public sealed record AoiParameterSpec(string Name, string DataType, string Usage = "Input", bool? Required = null,
    bool Visible = true, JsonElement? DefaultData = null, string? Description = null, bool Constant = false,
    string ExternalAccess = "Read/Write", string? AliasFor = null, string? Dimensions = null);
public sealed record AoiLocalSpec(string Name, string DataType, string? Dimensions = null, JsonElement? DefaultData = null,
    string? Description = null, string ExternalAccess = "Read/Write");
public sealed record AoiRoutineSpec(string Name, string Type = "RLL", JsonElement? Rungs = null,
    string? Code = null, string? Description = null);

/// <summary>AOI 定义构建与只读投影。复用已合入的完整初值生成器，不替换它。</summary>
public static class AoiBuilder
{
    static readonly HashSet<string> Atomic = new(StringComparer.OrdinalIgnoreCase)
    { "BOOL", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL", "TIME32", "TIME", "LTIME", "DT", "LDT" };
    public static string XPath(string name) => $"Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name='{name}']";
    public static string RoutineXPath(string name, string routine) => XPath(name) + $"/Routines/Routine[@Name='{routine}']";
    public static IEnumerable<XElement> Definitions(ProjectModel model) => model.Doc.Root!.Elements("Controller")
        .Elements("AddOnInstructionDefinitions").Elements().Where(e => e.Name == "AddOnInstructionDefinition" ||
            e.Name == "EncodedData" && (string?)e.Attribute("EncodedType") == "AddOnInstructionDefinition");
    public static XElement Definition(ProjectModel model, string name) => Definitions(model)
        .FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)) ?? throw new UserError($"没有 AOI {name}");

    public static string? DocumentLanguage(ProjectModel model)
    {
        var controller = model.Doc.Root!.Element("Controller")!;
        return (string?)controller.Attribute("CurrentProjectLanguage") ?? (string?)controller.Attribute("DefaultProjectLanguage");
    }

    public static string? ReadDocumentText(XElement? container, string? language)
    {
        if (container?.HasElements != true) return container?.Value;
        var texts = container.Elements("Localized" + container.Name.LocalName);
        return (texts.FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Lang"), language))
            ?? texts.FirstOrDefault())?.Value.Trim();
    }

    public static XElement RungComment(string value, string? language) => language is null
        ? new XElement("Comment", new XCData(value))
        : new XElement("Comment", new XElement("LocalizedComment", new XAttribute("Lang", language), new XCData(value)));

    public static void SetDescription(ProjectModel model, XElement definition, string? value)
    {
        if (value is null) return;
        var description = definition.Element("Description");
        if (description?.HasElements != true)
        {
            SetText(definition, "Description", value);
            return;
        }
        var language = DocumentLanguage(model) ?? throw new UserError("工程缺少文档语言，无法编辑多语言 AOI 描述。");
        var selected = description.Elements("LocalizedDescription")
            .FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Lang"), language));
        if (selected is not null) selected.ReplaceNodes(new XCData(value));
        else description.Add(new XElement("LocalizedDescription", new XAttribute("Lang", language), new XCData(value)));
    }

    public static XDocument Document(ProjectModel model, XElement definition) => new(
        new XDeclaration("1.0", "UTF-8", "yes"), new XElement("RSLogix5000Content",
            new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", model.SoftwareRevision),
            new XAttribute("TargetType", "Controller"), new XAttribute("ContainsContext", "true"),
            new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", model.ControllerName),
                new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"), definition))));

    public static XElement New(ProjectModel model, string name, string revision, string? description,
        IReadOnlyList<AoiParameterSpec> parameters, IReadOnlyList<AoiLocalSpec> locals, IReadOnlyList<AoiRoutineSpec> routines,
        string? vendor = null, string? revisionNote = null)
    {
        Ops.RequireName(name, "AOI 名");
        if (model.FindDataType(name) is not null || InstructionData.Contains(name)) throw new UserError("AOI 名与类型或内置指令冲突：" + name);
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var definition = new XElement("AddOnInstructionDefinition", new XAttribute("Use", "Target"), new XAttribute("Name", name), new XAttribute("Class", "Standard"),
            new XAttribute("Revision", revision), new XAttribute("ExecutePrescan", "false"), new XAttribute("ExecutePostscan", "false"),
            new XAttribute("ExecuteEnableInFalse", "false"), new XAttribute("CreatedDate", stamp), new XAttribute("EditedDate", stamp),
            new XAttribute("CreatedBy", "abmcp"), new XAttribute("EditedBy", "abmcp"), new XAttribute("SoftwareRevision", "v" + model.SoftwareRevision.TrimStart('v', 'V')));
        SetText(definition, "Description", description);
        SetText(definition, "RevisionNote", revisionNote);
        if (vendor is not null) definition.SetAttributeValue("Vendor", vendor);
        ReplaceParameters(model, definition, parameters);
        ReplaceLocals(model, definition, locals);
        ReplaceRoutines(definition, routines);
        ValidateLogic(model, definition);
        return definition;
    }

    public static void EnsureEditable(XElement definition)
    {
        if (definition.Name == "EncodedData" || definition.Descendants("EncodedData").Any() || definition.Attribute("EncodedType") is not null || definition.Element("EncryptedAOIContent") is not null ||
            definition.Elements().Any(e => e.Name.LocalName != "SignatureHistory" && e.Name.LocalName.Contains("Signature", StringComparison.OrdinalIgnoreCase) && e.HasElements) ||
            definition.Attributes().Any(a => a.Name.LocalName.Contains("SignatureID", StringComparison.OrdinalIgnoreCase) && a.Value is not ("" or "0")))
            throw new UserError("源码保护或带签名的 AOI 不允许由此工具改写");
    }

    public static void ValidateLogic(ProjectModel model, XElement definition)
    {
        var document = new XDocument(model.Doc);
        var controller = document.Root!.Element("Controller")!;
        var definitions = controller.Element("AddOnInstructionDefinitions");
        if (definitions is null) { definitions = new XElement("AddOnInstructionDefinitions"); controller.Add(definitions); }
        definitions.Elements("AddOnInstructionDefinition").Where(d => ProjectModel.Cmp.Equals((string?)d.Attribute("Name"), (string?)definition.Attribute("Name"))).Remove();
        definitions.Add(new XElement(definition));
        var temporary = ProjectModel.Load(document);
        var signatures = RungText.AoiSignatures(temporary);
        foreach (var routine in definition.Elements("Routines").Elements("Routine").Where(r => (string?)r.Attribute("Type") == "RLL"))
        foreach (var rung in routine.Elements("RLLContent").Elements("Rung"))
        {
            var parsed = RungText.Validate(rung.Element("Text")?.Value ?? "", signatures, RungText.Revision(model));
            if (parsed.Errors.Count > 0) throw new UserError("AOI RLL 预检失败：" + J.S(parsed.Errors));
        }
        var baseline = StaticChecker.Check(model).Diagnostics.Where(d => d.Severity == "error").ToHashSet();
        var introduced = StaticChecker.Check(temporary).Diagnostics.Where(d => d.Severity == "error" && !baseline.Contains(d)).ToList();
        if (introduced.Count > 0) throw new UserError("AOI 更新将引入自身或调用方静态错误，未导入：" + J.S(introduced));
    }

    public static void SetText(XElement parent, string key, string? value)
    {
        if (value is null) return;
        var old = parent.Element(key);
        if (old is not null) old.ReplaceNodes(new XCData(value));
        else
        {
            string[] order = ["CustomProperties", "Description", "RevisionNote", "SignatureHistory", "AdditionalHelpText", "EncryptionInfo", "Parameters", "LocalTags", "Tags", "Routines", "Dependencies", "DefaultData", "RLLContent", "STContent", "FBDContent"];
            var index = Array.IndexOf(order, key);
            var anchor = parent.Elements().FirstOrDefault(e => Array.IndexOf(order, e.Name.LocalName) > index);
            var element = new XElement(key, new XCData(value));
            if (anchor is null) parent.Add(element); else anchor.AddBeforeSelf(element);
        }
    }

    static XElement Default(ProjectModel model, string type, string? dimensions, JsonElement? value)
    {
        var element = L5xBuilder.BuildDecoratedData(model, type, dimensions, value);
        element.Name = "DefaultData";
        return element;
    }

    public static void ReplaceParameters(ProjectModel model, XElement definition, IReadOnlyList<AoiParameterSpec> parameters)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EnableIn", "EnableOut" };
        var container = new XElement("Parameters");
        foreach (var name in new[] { "EnableIn", "EnableOut" })
            container.Add(new XElement("Parameter", new XAttribute("Name", name), new XAttribute("TagType", "Base"),
                new XAttribute("DataType", "BOOL"), new XAttribute("Usage", name == "EnableIn" ? "Input" : "Output"),
                new XAttribute("Radix", "Decimal"), new XAttribute("Required", "false"), new XAttribute("Visible", "false"),
                new XAttribute("ExternalAccess", "Read Only")));
        foreach (var parameter in parameters)
        {
            Ops.RequireName(parameter.Name, "参数名");
            if (!names.Add(parameter.Name)) throw new UserError("重复或保留参数名：" + parameter.Name);
            var usage = new[] { "Input", "Output", "InOut" }.FirstOrDefault(x => x.Equals(parameter.Usage, StringComparison.OrdinalIgnoreCase))
                ?? throw new UserError("Usage 只能是 Input/Output/InOut");
            var required = parameter.Required ?? usage == "InOut";
            if (required && !parameter.Visible) throw new UserError("Required 参数必须 Visible：" + parameter.Name);
            if (usage == "InOut" && (!required || parameter.DefaultData is not null || parameter.Constant))
                throw new UserError("InOut 必须 Required，且不能带 DefaultData/Constant");
            if (usage != "InOut" && !Atomic.Contains(parameter.DataType)) throw new UserError("结构/数组参数必须使用 InOut：" + parameter.Name);
            L5xBuilder.ParseDimensions(parameter.Dimensions);
            if (!string.IsNullOrWhiteSpace(parameter.Dimensions) && usage != "InOut") throw new UserError("数组参数必须使用 InOut：" + parameter.Name);
            if (parameter.Constant && usage != "Input") throw new UserError("Constant 仅适用于 Input 参数");
            var element = new XElement("Parameter", new XAttribute("Name", parameter.Name), new XAttribute("TagType", parameter.AliasFor is null ? "Base" : "Alias"),
                new XAttribute("DataType", parameter.DataType), new XAttribute("Usage", usage), new XAttribute("Required", required.ToString().ToLowerInvariant()),
                new XAttribute("Visible", parameter.Visible.ToString().ToLowerInvariant()));
            if (usage == "InOut") element.Add(new XAttribute("Constant", "false"));
            else element.Add(new XAttribute("ExternalAccess", L5xBuilder.NormalizeExternalAccess(parameter.ExternalAccess)));
            if (Atomic.Contains(parameter.DataType)) element.Add(new XAttribute("Radix", parameter.DataType is "REAL" or "LREAL" ? "Float" : "Decimal"));
            if (parameter.Constant) element.Add(new XAttribute("Constant", "true"));
            if (!string.IsNullOrWhiteSpace(parameter.Dimensions)) element.Add(new XAttribute("Dimensions", parameter.Dimensions));
            if (parameter.AliasFor is not null)
            {
                if (usage == "InOut" || parameter.DefaultData is not null) throw new UserError("Alias 参数不能使用 InOut/DefaultData");
                element.Add(new XAttribute("AliasFor", parameter.AliasFor));
            }
            if (parameter.Description is not null) element.Add(new XElement("Description", new XCData(parameter.Description)));
            if (parameter.DefaultData is not null) element.Add(Default(model, parameter.DataType, null, parameter.DefaultData));
            container.Add(element);
        }
        ReplaceSection(definition, "Parameters", container);
        ValidateInterface(definition);
    }

    public static void ReplaceLocals(ProjectModel model, XElement definition, IReadOnlyList<AoiLocalSpec> locals)
    {
        var names = definition.Element("Parameters")?.Elements("Parameter").Select(p => (string)p.Attribute("Name")!).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var container = new XElement("LocalTags");
        foreach (var local in locals)
        {
            Ops.RequireName(local.Name, "本地标签名");
            if (!names.Add(local.Name)) throw new UserError("本地标签与参数重名：" + local.Name);
            L5xBuilder.ParseDimensions(local.Dimensions);
            var element = new XElement("LocalTag", new XAttribute("Name", local.Name), new XAttribute("DataType", local.DataType),
                new XAttribute("ExternalAccess", L5xBuilder.NormalizeExternalAccess(local.ExternalAccess)));
            if (!string.IsNullOrWhiteSpace(local.Dimensions)) element.Add(new XAttribute("Dimensions", local.Dimensions));
            if (Atomic.Contains(local.DataType)) element.Add(new XAttribute("Radix", local.DataType is "REAL" or "LREAL" ? "Float" : "Decimal"));
            if (local.Description is not null) element.Add(new XElement("Description", new XCData(local.Description)));
            if (local.DefaultData is not null) element.Add(Default(model, local.DataType, local.Dimensions, local.DefaultData));
            container.Add(element);
        }
        ReplaceSection(definition, "LocalTags", container);
    }

    public static void ReplaceRoutines(XElement definition, IReadOnlyList<AoiRoutineSpec> routines)
    {
        if (routines.Count(r => r.Name.Equals("Logic", StringComparison.OrdinalIgnoreCase)) != 1) throw new UserError("AOI 必须且只能有一个 Logic 例程");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var container = new XElement("Routines");
        foreach (var spec in routines)
        {
            if (!new[] { "Logic", "Prescan", "Postscan", "EnableInFalse" }.Contains(spec.Name, StringComparer.OrdinalIgnoreCase) || !names.Add(spec.Name))
                throw new UserError("非法或重复 AOI 例程名：" + spec.Name);
            var type = spec.Type.ToUpperInvariant();
            var routine = new XElement("Routine", new XAttribute("Name", spec.Name), new XAttribute("Type", type));
            if (spec.Description is not null) routine.Add(new XElement("Description", new XCData(spec.Description)));
            if (type == "RLL")
            {
                var rungs = spec.Rungs is null ? new List<RungSpec> { new("NOP();") } : Tools.WriteTools.ParseRungs(spec.Rungs.Value.GetRawText());
                routine.Add(new XElement("RLLContent", rungs.Select((r, i) => new XElement("Rung", new XAttribute("Number", i), new XAttribute("Type", "N"),
                    r.Comment is null ? null : new XElement("Comment", new XCData(r.Comment)), new XElement("Text", new XCData(L5xBuilder.NormalizeRung(r.Text)))))));
            }
            else if (type == "ST")
            {
                var lines = (spec.Code ?? ";").Replace("\r", "").Split('\n');
                var errors = Tools.WriteTools.StPrecheck(lines.ToList());
                if (errors.Count > 0) throw new UserError("AOI ST 结构预检失败：" + J.S(errors));
                routine.Add(new XElement("STContent", lines.Select((line, i) => new XElement("Line", new XAttribute("Number", i), new XCData(line)))));
            }
            else throw new UserError("本轮 AOI 只支持 RLL/ST");
            container.Add(routine);
        }
        foreach (var mode in new[] { "Prescan", "Postscan", "EnableInFalse" }) definition.SetAttributeValue("Execute" + mode, names.Contains(mode).ToString().ToLowerInvariant());
        ReplaceSection(definition, "Routines", container);
    }

    static void ReplaceSection(XElement definition, string name, XElement replacement)
    {
        var old = definition.Element(name);
        if (old is not null) old.ReplaceWith(replacement);
        else definition.Add(replacement);
    }

    // Update patches retain the exported XML, including both L5K and Decorated defaults.
    // Unlike creation records, JsonElement preserves the distinction between omitted fields and defaults.
    public static JsonElement? Field(JsonElement patch, string name)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new UserError("更新条目必须是 JSON 对象");
        foreach (var property in patch.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null)
                return property.Value;
        return null;
    }

    public static void MergeTags(ProjectModel model, XElement definition, IReadOnlyList<JsonElement> patches, bool parameters)
    {
        string section = parameters ? "Parameters" : "LocalTags", itemName = parameters ? "Parameter" : "LocalTag";
        var container = definition.Element(section);
        if (container is null) { container = new XElement(section); definition.Add(container); }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in patches)
        {
            var name = Field(patch, "name")?.GetString() ?? throw new UserError("更新条目缺少 name");
            Ops.RequireName(name, "标签名");
            if (!seen.Add(name) || parameters && (name.Equals("EnableIn", StringComparison.OrdinalIgnoreCase) || name.Equals("EnableOut", StringComparison.OrdinalIgnoreCase))) throw new UserError("重复或保留参数名：" + name);
            var old = container.Elements(itemName).FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));
            if (old is null)
            {
                if (Field(patch, "dataType") is null) throw new UserError("新增标签必须指定 dataType：" + name);
                var temp = new XElement(definition);
                if (parameters)
                {
                    temp.Element("LocalTags")?.Remove();
                    ReplaceParameters(model, temp, [J.Parse<AoiParameterSpec>(patch.GetRawText(), section)]);
                }
                else ReplaceLocals(model, temp, [J.Parse<AoiLocalSpec>(patch.GetRawText(), section)]);
                container.Add(new XElement(temp.Element(section)!.Elements(itemName).Single(e => (string?)e.Attribute("Name") == name)));
                continue;
            }
            var typeBefore = (string?)old.Attribute("DataType");
            var dimensionsBefore = (string?)old.Attribute("Dimensions");
            foreach (var attribute in new[] { "DataType", "Usage", "Required", "Visible", "Constant", "ExternalAccess", "AliasFor", "Dimensions" })
            {
                var value = Field(patch, attribute); if (value is null) continue;
                if (!parameters && attribute is "Usage" or "Required" or "Visible" or "Constant" or "AliasFor") throw new UserError("本地标签不支持字段：" + attribute);
                bool flag = attribute is "Required" or "Visible" or "Constant";
                string text;
                if (flag)
                {
                    if (value.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new UserError(attribute + " 必须是布尔值");
                    text = value.Value.GetBoolean().ToString().ToLowerInvariant();
                }
                else if (attribute == "Dimensions" && value.Value.ValueKind == JsonValueKind.Number) text = value.Value.GetRawText();
                else
                {
                    if (value.Value.ValueKind != JsonValueKind.String) throw new UserError(attribute + " 必须是字符串");
                    text = value.Value.GetString() ?? "";
                }
                if (attribute == "Usage") text = new[] { "Input", "Output", "InOut" }.FirstOrDefault(x => x.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? throw new UserError("Usage 只能是 Input/Output/InOut");
                if (attribute == "ExternalAccess") text = L5xBuilder.NormalizeExternalAccess(text);
                old.SetAttributeValue(attribute, attribute is "Dimensions" or "AliasFor" && text.Length == 0 ? null : text);
            }
            SetText(old, "Description", Field(patch, "description")?.GetString());
            var type = (string?)old.Attribute("DataType") ?? throw new UserError("dataType 为空");
            var dimensions = (string?)old.Attribute("Dimensions"); L5xBuilder.ParseDimensions(dimensions);
            if (typeBefore != type) old.SetAttributeValue("Radix", Atomic.Contains(type) ? (type.Equals("REAL", StringComparison.OrdinalIgnoreCase) || type.Equals("LREAL", StringComparison.OrdinalIgnoreCase) ? "Float" : "Decimal") : null);
            var defaultData = Field(patch, "defaultData");
            if (defaultData is not null)
            {
                old.Elements("DefaultData").Remove(); old.Add(Default(model, type, dimensions, defaultData));
            }
            else if ((typeBefore != type || dimensionsBefore != dimensions) && old.Elements("DefaultData").Any())
                throw new UserError("改变类型/维度时必须同时明确指定 DefaultData：" + name);
            if (parameters)
            {
                var usage = (string?)old.Attribute("Usage");
                if (usage is not ("Input" or "Output" or "InOut")) throw new UserError("Usage 只能是 Input/Output/InOut");
                bool required = (bool?)old.Attribute("Required") ?? false, visible = (bool?)old.Attribute("Visible") ?? false;
                if (required && !visible) throw new UserError("Required 参数必须 Visible：" + name);
                if (usage == "InOut")
                {
                    if (!required || old.Elements("DefaultData").Any() || (bool?)old.Attribute("Constant") == true) throw new UserError("InOut 必须 Required 且不能有 DefaultData/Constant");
                    old.Attribute("ExternalAccess")?.Remove(); old.SetAttributeValue("Constant", "false");
                }
                else if (!Atomic.Contains(type) || !string.IsNullOrEmpty(dimensions)) throw new UserError("结构/数组参数必须使用 InOut：" + name);
                else if (old.Attribute("ExternalAccess") is null) old.SetAttributeValue("ExternalAccess", "Read/Write");
                if ((bool?)old.Attribute("Constant") == true && usage != "Input") throw new UserError("Constant 仅适用于 Input 参数");
            }
        }
        ValidateInterface(definition);
    }

    public static void MergeRoutines(XElement definition, IReadOnlyList<JsonElement> patches)
    {
        var container = definition.Element("Routines") ?? throw new UserError("AOI 缺少 Routines");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in patches)
        {
            var name = Field(patch, "name")?.GetString() ?? throw new UserError("例程更新缺少 name");
            if (!new[] { "Logic", "Prescan", "Postscan", "EnableInFalse" }.Contains(name, StringComparer.OrdinalIgnoreCase) || !seen.Add(name)) throw new UserError("非法或重复例程名：" + name);
            var old = container.Elements("Routine").FirstOrDefault(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), name));
            var type = Field(patch, "type")?.GetString()?.ToUpperInvariant() ?? (string?)old?.Attribute("Type") ?? "RLL";
            var rungs = Field(patch, "rungs"); var code = Field(patch, "code")?.GetString();
            if (old is not null && rungs is null && code is null)
            {
                if (type != (string?)old.Attribute("Type")) throw new UserError("改变例程类型必须指定 rungs/code");
                SetText(old, "Description", Field(patch, "description")?.GetString()); continue;
            }
            if (type == "RLL" && code is not null || type == "ST" && rungs is not null) throw new UserError("rungs/code 与例程类型不匹配");
            var temp = new XElement("AddOnInstructionDefinition");
            var specs = new List<AoiRoutineSpec>();
            if (!name.Equals("Logic", StringComparison.OrdinalIgnoreCase)) specs.Add(new("Logic"));
            specs.Add(new(name, type, rungs, code, Field(patch, "description")?.GetString()));
            ReplaceRoutines(temp, specs);
            var next = temp.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), name));
            if (old is null) container.Add(new XElement(next));
            else
            {
                old.SetAttributeValue("Type", type);
                old.Elements().Where(e => e.Name == "RLLContent" || e.Name == "STContent" || e.Name == "FBDContent").Remove();
                old.Add(next.Elements().Where(e => e.Name != "Description").Select(e => new XElement(e)));
                SetText(old, "Description", Field(patch, "description")?.GetString());
            }
        }
        SyncModes(definition);
    }

    public static void RemoveMembers(XElement definition, JsonElement? remove)
    {
        if (remove is null) return;
        foreach (var (section, item) in new[] { ("Parameters", "Parameter"), ("LocalTags", "LocalTag"), ("Routines", "Routine") })
        {
            var names = Field(remove.Value, section); if (names is null) continue;
            if (names.Value.ValueKind != JsonValueKind.Array) throw new UserError("remove 集合必须为名称数组");
            foreach (var value in names.Value.EnumerateArray())
            {
                var name = value.GetString() ?? throw new UserError("remove 名称不能为空");
                if (name.Equals("Logic", StringComparison.OrdinalIgnoreCase) || name.Equals("EnableIn", StringComparison.OrdinalIgnoreCase) || name.Equals("EnableOut", StringComparison.OrdinalIgnoreCase)) throw new UserError("不允许删除系统参数或 Logic");
                var element = definition.Elements(section).Elements(item).FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)) ?? throw new UserError("remove 找不到成员：" + name);
                element.Remove();
            }
        }
        SyncModes(definition);
    }

    static void SyncModes(XElement definition)
    {
        var names = definition.Elements("Routines").Elements("Routine").Select(e => (string?)e.Attribute("Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in new[] { "Prescan", "Postscan", "EnableInFalse" }) definition.SetAttributeValue("Execute" + mode, names.Contains(mode).ToString().ToLowerInvariant());
    }

    public static void ValidateInterface(XElement definition)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in definition.Elements("Parameters").Elements("Parameter").Concat(definition.Elements("LocalTags").Elements("LocalTag")))
            if (!names.Add((string?)tag.Attribute("Name") ?? "")) throw new UserError("参数/本地标签重名：" + (string?)tag.Attribute("Name"));
    }
}
