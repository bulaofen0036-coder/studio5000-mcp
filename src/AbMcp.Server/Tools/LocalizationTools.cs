using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class LocalizationTools
{
    static readonly Regex LangRx = new(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.Compiled);

    static void ValidateLangMap(Dictionary<string, string> texts)
    {
        if (texts.Count == 0) throw new UserError("texts 为空");
        foreach (var k in texts.Keys)
            if (!LangRx.IsMatch(k.Trim())) throw new UserError($"非法语言码「{k}」（应符合 RFC1766，如 en-US、zh-CN）");
    }

    static Dictionary<string, string> ReadLocalized(XElement? container, string childTag)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (container is null) return map;
        var loc = container.Elements(childTag).ToList();
        if (loc.Count > 0)
        {
            foreach (var l in loc)
                if ((string?)l.Attribute("Lang") is { Length: > 0 } lang)
                    map[lang] = l.Value.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(container.Value))
        {
            map["default"] = container.Value.Trim();
        }
        return map;
    }

    static XElement BuildLocalizedContainer(string containerTag, string childTag, Dictionary<string, string> texts)
    {
        var el = new XElement(containerTag);
        foreach (var kv in texts.Where(kv => !string.IsNullOrEmpty(kv.Value)))
            el.Add(new XElement(childTag, new XAttribute("Lang", kv.Key.Trim()), new XCData(kv.Value)));
        return el;
    }

    public static void LocalizeProjectDocuments(XElement controller, string language)
    {
        foreach (var element in controller.Descendants("Description").Concat(controller.Descendants("Comment")).ToList())
        {
            // The L5X Sheet/Description contains the FBD sheet name (1756-RM014, Sheet guidelines).
            var localized = (element.Name.LocalName, element.Parent?.Name.LocalName) switch
            {
                ("Description", "Controller" or "Tag" or "DataType" or "Member" or "Program" or "Routine" or
                    "Task" or "Module" or "AddOnInstructionDefinition" or "Parameter" or "LocalTag" or
                    "EquipmentPhase" or "EquipmentSequence" or "Trend" or "DataLog") => "LocalizedDescription",
                ("Comment", "Rung" or "Comments") => "LocalizedComment",
                _ => null,
            };
            if (localized is not null && !element.HasElements && !string.IsNullOrWhiteSpace(element.Value))
                element.ReplaceNodes(new XElement(localized, new XAttribute("Lang", language), new XCData(element.Value.Trim())));
        }
    }

    [McpServerTool(Name = "GetLocalizedDocs", ReadOnly = true), Description("""
        读取对象的多语言描述或梯级注释（en-US、zh-CN 等）。
        kind：controller / tag / datatype / aoi / program / routine / rung。
        """)]
    public static Task<CallToolResult> GetLocalizedDocs(Session s,
        [Description("controller / tag / datatype / aoi / program / routine / rung")] string kind,
        [Description("对象名（controller 可空；rung 传例程名）")] string? name = null,
        [Description("程序名（program tag / routine / rung 用）")] string? program = null,
        [Description("梯级号（仅 kind=rung 用，0 起）")] int? rung = null) => Tool.Run(s, nameof(GetLocalizedDocs), async _ =>
    {
        var m = await s.ModelAsync();
        var c = m.Doc.Root!.Element("Controller")!;
        var k = kind.Trim().ToLowerInvariant();
        XElement? target = k switch
        {
            "controller" => c.Element("Description"),
            "tag" => FindTagEl(c, name ?? throw new UserError("缺标签名"), program)?.Element("Description"),
            "datatype" => c.Elements("DataTypes").Elements("DataType").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name))?.Element("Description"),
            "aoi" => c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name))?.Element("Description"),
            "program" => c.Elements("Programs").Elements("Program").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name))?.Element("Description"),
            "routine" => FindRoutineEl(c, program ?? throw new UserError("缺 program"), name ?? throw new UserError("缺例程名"))?.Element("Description"),
            "rung" => FindRungEl(c, program ?? throw new UserError("缺 program"), name ?? throw new UserError("缺例程名"), rung ?? throw new UserError("缺 rung 号"))?.Element("Comment"),
            _ => throw new UserError($"不支持的 kind「{kind}」"),
        };
        var childTag = k == "rung" ? "LocalizedComment" : "LocalizedDescription";
        var texts = ReadLocalized(target, childTag);
        return new { kind = k, name, program, rung, count = texts.Count, texts };
    });

    [McpServerTool(Name = "SetLocalizedDocs"), Description("""
        写入对象的多语言描述或梯级注释（支持 tag / datatype / program / routine / rung / controller）。
        单语言工程先用 SetControllerProperties 设置 currentProjectLanguage 和 defaultProjectLanguage，再写多语言文档。
        texts 是 JSON 对象，如 {"en-US":"Start button","zh-CN":"启动按钮"}（值空串=清除该语言）。
        保留原有其他语言（replaceAll=true 替换全部语言）。
        """)]
    public static Task<CallToolResult> SetLocalizedDocs(Session s,
        [Description("controller / tag / datatype / program / routine / rung")] string kind,
        [Description("语言码→文本 JSON 对象，如 {\"en-US\":\"Start\",\"zh-CN\":\"启动\"}")] string texts,
        [Description("对象名（controller 可空；rung 传例程名）")] string? name = null,
        [Description("程序名（program tag / routine / rung 用）")] string? program = null,
        [Description("梯级号（仅 kind=rung 用，0 起）")] int? rung = null,
        [Description("true=替换全部语言，false=合并保留已有语言")] bool replaceAll = false) => Tool.Run(s, nameof(SetLocalizedDocs), async p =>
    {
        var incoming = J.Parse<Dictionary<string, string>>(texts, "texts");
        ValidateLangMap(incoming);
        var k = kind.Trim().ToLowerInvariant();
        var m = await s.ModelAsync();
        if (string.IsNullOrWhiteSpace(AoiBuilder.DocumentLanguage(m)))
            throw new UserError("工程未启用多语言文档，未写入。先用 SetControllerProperties 设置 currentProjectLanguage 和 defaultProjectLanguage（例如 en-US）。");
        Dictionary<string, string> expected;

        Dictionary<string, string> Merge(XElement? existing, string childTag)
        {
            var map = replaceAll ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : ReadLocalized(existing, childTag);
            map.Remove("default");
            foreach (var kv in incoming)
            {
                var lang = kv.Key.Trim();
                if (string.IsNullOrEmpty(kv.Value)) map.Remove(lang);
                else map[lang] = kv.Value;
            }
            return map;
        }

        void EnsureAllProjDocTrans(XDocument d)
        {
            var eo = (string?)d.Root?.Attribute("ExportOptions") ?? "";
            if (!eo.Contains("AllProjDocTrans", StringComparison.OrdinalIgnoreCase))
                d.Root?.SetAttributeValue("ExportOptions", (eo + " AllProjDocTrans").Trim());
        }

        if (k == "controller")
        {
            var fullL5x = await s.ExportFullAsync();
            var doc = XDocument.Load(fullL5x, LoadOptions.PreserveWhitespace);
            EnsureAllProjDocTrans(doc);
            var ctrl = doc.Root!.Element("Controller")!;
            expected = Merge(ctrl.Element("Description"), "LocalizedDescription");
            ctrl.Elements("Description").Remove();
            if (expected.Count > 0) ctrl.AddFirst(BuildLocalizedContainer("Description", "LocalizedDescription", expected));
            L5xBuilder.Save(doc, fullL5x);
            await s.ReloadFromL5xAsync(fullL5x);
        }
        else if (k == "rung")
        {
            if (program is null || name is null || rung is null) throw new UserError("kind=rung 必须提供 program、name（例程名）和 rung（梯级号）");
            var rt = m.FindRoutine(program, name) ?? throw new UserError($"找不到例程 {program}/{name}");
            if (rt.Type != "RLL") throw new UserError($"{program}/{name} 不是 RLL 例程");
            var file = s.NewWorkFile("locrung");
            await p!.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, name), file);
            var doc = XDocument.Load(file);
            EnsureAllProjDocTrans(doc);
            var rtnEl = Ops.PickRoutine(doc, name);
            var rungEl = rtnEl.Descendants("Rung").FirstOrDefault(g => (string?)g.Attribute("Number") == rung.Value.ToString())
                ?? throw new UserError($"例程 {program}/{name} 没有第 {rung} 条梯级");
            expected = Merge(rungEl.Element("Comment"), "LocalizedComment");
            rungEl.Elements("Comment").Remove();
            if (expected.Count > 0)
            {
                var cmtEl = BuildLocalizedContainer("Comment", "LocalizedComment", expected);
                rungEl.AddFirst(cmtEl);
            }
            // 整例程覆盖导入（最稳，能完整保留 LocalizedComment）
            L5xBuilder.Save(doc, file);
            await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(name)) throw new UserError($"kind={k} 必须提供 name");
            var xpath = k switch
            {
                "tag" => WriteTools.TagPath(name, program),
                "datatype" => $"Controller/DataTypes/DataType[@Name='{name}']",
                "program" => $"Controller/Programs/Program[@Name='{name}']",
                "routine" => Ops.RoutineXPath(program ?? throw new UserError("缺 program"), name),
                _ => throw new UserError($"不支持写入多语言的 kind「{kind}」"),
            };
            var file = s.NewWorkFile("locdoc");
            await p!.PartialExportToXmlFileAsync(xpath, file);
            var doc = XDocument.Load(file);
            EnsureAllProjDocTrans(doc);
            var targetTag = k switch { "tag" => "Tag", "datatype" => "DataType", "program" => "Program", "routine" => "Routine", _ => "" };
            var el = doc.Descendants(targetTag).First(x => (string?)x.Attribute("Use") != "Reference" && ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name));
            expected = Merge(el.Element("Description"), "LocalizedDescription");
            var newDesc = expected.Count > 0 ? BuildLocalizedContainer("Description", "LocalizedDescription", expected) : null;
            if (k == "tag") L5xBuilder.SetTagChildInOrder(el, "Description", newDesc);
            else { el.Elements("Description").Remove(); if (newDesc is not null) el.AddFirst(newDesc); }
            L5xBuilder.Save(doc, file);
            await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        }

        s.MarkChanged("localizedDocs", program, k is "routine" or "rung" ? name : null, $"{k}:{name}");
        // 回读确认
        var m2 = await s.ModelAsync();
        var c2 = m2.Doc.Root!.Element("Controller")!;
        XElement? checkEl = k switch
        {
            "controller" => c2.Element("Description"),
            "tag" => FindTagEl(c2, name!, program)?.Element("Description"),
            "datatype" => c2.Elements("DataTypes").Elements("DataType").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name))?.Element("Description"),
            "program" => c2.Elements("Programs").Elements("Program").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name))?.Element("Description"),
            "routine" => FindRoutineEl(c2, program!, name!)?.Element("Description"),
            "rung" => FindRungEl(c2, program!, name!, rung!.Value)?.Element("Comment"),
            _ => null,
        };
        var readBack = ReadLocalized(checkEl, k == "rung" ? "LocalizedComment" : "LocalizedDescription");
        if (readBack.Count != expected.Count || expected.Any(entry => !readBack.TryGetValue(entry.Key, out var text) || text != entry.Value.Trim()))
            throw new UserError($"{k} {name} 的多语言文档回读与请求不一致。请用 GetLocalizedDocs 核对当前工程内容。");
        return new { updated = true, kind = k, name, program, rung, texts = readBack };
    });

    static XElement? FindTagEl(XElement c, string name, string? program)
    {
        var tags = program is null ? c.Element("Tags")
            : c.Elements("Programs").Elements("Program").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), program))?.Element("Tags");
        return tags?.Elements("Tag").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name));
    }

    static XElement? FindRoutineEl(XElement c, string program, string routine) =>
        c.Elements("Programs").Elements("Program").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), program))?
            .Elements("Routines").Elements("Routine").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), routine));

    static XElement? FindRungEl(XElement c, string program, string routine, int rung) =>
        FindRoutineEl(c, program, routine)?.Descendants("Rung").FirstOrDefault(g => (string?)g.Attribute("Number") == rung.ToString());
}
