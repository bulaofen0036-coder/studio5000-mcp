using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class AoiTools
{
    public static object Describe(XElement definition, string? documentLanguage = null)
    {
        string? Description(XElement element) => AoiBuilder.ReadDocumentText(element.Element("Description"), documentLanguage);
        object? DefaultData(XElement element)
        {
            var wrapper = new XElement("Tag", element.Elements("DefaultData").Select(data => new XElement("Data", data.Attributes(), data.Nodes())));
            return ReadTools.DecodeData(wrapper);
        }
        object Tag(XElement element) => new
        {
            name = (string?)element.Attribute("Name"), dataType = (string?)element.Attribute("DataType"), usage = (string?)element.Attribute("Usage"),
            dimensions = (string?)element.Attribute("Dimensions"), aliasFor = (string?)element.Attribute("AliasFor"),
            required = (bool?)element.Attribute("Required"), visible = (bool?)element.Attribute("Visible"), constant = (bool?)element.Attribute("Constant"),
            externalAccess = (string?)element.Attribute("ExternalAccess"), description = Description(element),
            defaultData = DefaultData(element), defaultDataXml = element.Elements("DefaultData").Select(x => x.ToString(SaveOptions.DisableFormatting)),
        };
        return new
        {
            name = (string?)definition.Attribute("Name"), revision = (string?)definition.Attribute("Revision"),
            revisionNote = definition.Element("RevisionNote")?.Value, vendor = (string?)definition.Attribute("Vendor"),
            description = Description(definition),
            @protected = definition.Name == "EncodedData" || definition.Descendants("EncodedData").Any() || definition.Attribute("EncodedType") is not null || definition.Element("EncryptedAOIContent") is not null,
            signed = definition.Attributes().Any(a => a.Name.LocalName.EndsWith("SignatureID", StringComparison.OrdinalIgnoreCase) && a.Value is not ("" or "0")),
            executePrescan = (bool?)definition.Attribute("ExecutePrescan") ?? false,
            executePostscan = (bool?)definition.Attribute("ExecutePostscan") ?? false,
            executeEnableInFalse = (bool?)definition.Attribute("ExecuteEnableInFalse") ?? false,
            protection = definition.Attributes().Where(a => a.Name.LocalName.Contains("Protect", StringComparison.OrdinalIgnoreCase) || a.Name.LocalName.Contains("Encrypt", StringComparison.OrdinalIgnoreCase)).ToDictionary(a => a.Name.LocalName, a => a.Value),
            signature = definition.Attributes().Where(a => a.Name.LocalName.Contains("Signature", StringComparison.OrdinalIgnoreCase)).ToDictionary(a => a.Name.LocalName, a => a.Value),
            parameters = definition.Elements("Parameters").Elements("Parameter").Select(Tag).ToList(),
            localTags = definition.Elements("LocalTags").Elements("LocalTag").Select(Tag).ToList(),
            routines = definition.Elements("Routines").Elements("Routine").Select(r => new
            {
                name = (string?)r.Attribute("Name"), type = (string?)r.Attribute("Type"), description = Description(r),
                rungs = r.Elements("RLLContent").Elements("Rung").Select(g => new { n = (int?)g.Attribute("Number"), text = g.Element("Text")?.Value.Trim(),
                    comment = AoiBuilder.ReadDocumentText(g.Element("Comment"), documentLanguage)?.Trim() }),
                lines = r.Elements("STContent").Elements("Line").Select(l => new { n = (int?)l.Attribute("Number"), text = l.Value }),
            }).ToList(),
        };
    }

    [McpServerTool(Name = "CreateAoi"), Description("创建 RLL/ST AOI。parameters/localTags/routines 为 JSON 数组；例程对象 {name:Logic|Prescan|Postscan|EnableInFalse,type:RLL|ST,rungs:[{text,comment}] 或 code:ST原文}。自动补 EnableIn/EnableOut。参数对象 {name,dataType,usage:Input|Output|InOut,required,visible,defaultData,description}，本地标签对象 {name,dataType,dimensions,defaultData,description}，字段名不区分大小写；defaultData 为 JSON 初值（如 TIMER 写 {\"PRE\":2000}），InOut 禁止默认值。完整示例见 GetAuthoringGuide(aoi)。RLL调用实参仅列实例和Required参数；Visible可选参数通过实例成员访问。")]
    public static Task<CallToolResult> CreateAoi(Session s, string name, string parameters = "[]", string localTags = "[]", string? routines = null,
        string revision = "1.0", string? description = null, string? vendor = null, string? revisionNote = null) => Tool.Run(s, nameof(CreateAoi), async _ =>
    {
        var model = await s.ModelAsync();
        if (AoiBuilder.Definitions(model).Any(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)))
        {
            AoiBuilder.EnsureEditable(AoiBuilder.Definition(model, name));
            throw new UserError("AOI 已存在，请使用 UpdateAoi：" + name);
        }
        var parsedRoutines = routines is null ? new List<AoiRoutineSpec> { new("Logic") } : J.Parse<List<AoiRoutineSpec>>(routines, "routines");
        var definition = AoiBuilder.New(model, name, revision, description, J.Parse<List<AoiParameterSpec>>(parameters, "parameters"), J.Parse<List<AoiLocalSpec>>(localTags, "localTags"), parsedRoutines, vendor, revisionNote);
        var result = await Ops.ImportFragment(s, AoiBuilder.Document(model, definition), "aoi_create", overwrite: false);
        s.MarkChanged("aoi", null, name, "create");
        return new { created = name, aoi = Describe(AoiBuilder.Definition(await s.ModelAsync(), name), AoiBuilder.DocumentLanguage(model)), result };
    });

    [McpServerTool(Name = "UpdateAoi"), Description("按名称合并更新未保护/未签名 AOI。parameters/localTags/routines 为对象数组；省略或null字段保留，例程未给rungs/code时保留原逻辑。删除必须显式remove={parameters:[名称],localTags:[名称],routines:[名称]}。")]
    public static Task<CallToolResult> UpdateAoi(Session s, string name, string? parameters = null, string? localTags = null, string? routines = null,
        string? revision = null, string? description = null, string? vendor = null, string? revisionNote = null, string? remove = null) => Tool.Run(s, nameof(UpdateAoi), async p =>
    {
        Ops.RequireName(name, "AOI 名");
        var model = await s.ModelAsync();
        AoiBuilder.EnsureEditable(AoiBuilder.Definition(model, name));
        var file = s.NewWorkFile("aoi_current");
        await p!.PartialExportToXmlFileAsync(AoiBuilder.XPath(name), file);
        var definition = new XElement(XDocument.Load(file).Descendants("AddOnInstructionDefinition").First(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)));
        AoiBuilder.EnsureEditable(definition);
        if (revision is not null) definition.SetAttributeValue("Revision", revision);
        if (vendor is not null) definition.SetAttributeValue("Vendor", vendor);
        AoiBuilder.SetDescription(model, definition, description);
        AoiBuilder.SetText(definition, "RevisionNote", revisionNote);
        AoiBuilder.RemoveMembers(definition, remove is null ? null : J.Parse<JsonElement>(remove, "remove"));
        if (parameters is not null) AoiBuilder.MergeTags(model, definition, J.Parse<List<JsonElement>>(parameters, "parameters"), true);
        if (localTags is not null) AoiBuilder.MergeTags(model, definition, J.Parse<List<JsonElement>>(localTags, "localTags"), false);
        if (routines is not null) AoiBuilder.MergeRoutines(definition, J.Parse<List<JsonElement>>(routines, "routines"));
        AoiBuilder.ValidateInterface(definition);
        AoiBuilder.ValidateLogic(model, definition);
        definition.SetAttributeValue("Use", "Target");
        var result = await Ops.ImportFragment(s, AoiBuilder.Document(model, definition), "aoi_update");
        s.MarkChanged("aoi", null, name, "update");
        return new { updated = name, aoi = Describe(AoiBuilder.Definition(await s.ModelAsync(), name), AoiBuilder.DocumentLanguage(model)), result };
    });

    static XDocument RungDocument(ProjectModel model, string program, string routine, IEnumerable<XElement> rungs)
    {
        var container = new XElement("RLLContent", new XAttribute("Use", "Context"), rungs);
        var routineNode = new XElement("Routine", new XAttribute("Use", "Context"), new XAttribute("Name", routine), new XAttribute("Type", "RLL"), container);
        var owner = new XElement("Programs", new XAttribute("Use", "Context"), new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", program), new XElement("Routines", new XAttribute("Use", "Context"), routineNode)));
        return new XDocument(new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", model.SoftwareRevision),
            new XAttribute("TargetType", "Rung"), new XAttribute("ContainsContext", "true"), new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", model.ControllerName), owner)));
    }

    static async Task<XElement> ExportRoutine(Session s, string path, string routine)
    {
        var file = s.NewWorkFile("rung_readback");
        await s.RequireProject().PartialExportToXmlFileAsync(path, file);
        return Ops.PickRoutine(XDocument.Load(file), routine);
    }

    internal sealed record InstanceState(string? Program, string Name, XElement Tag);
    internal sealed record OverwriteProof(XElement Definition, int InstanceTagsChecked, int OuterDefinitionsChecked, string SnapshotDirectory);

    internal static async Task<XElement> ExportDefinition(Session s, string name)
    {
        var file = s.NewWorkFile("aoi_definition_readback");
        await s.RequireProject().PartialExportToXmlFileAsync(AoiBuilder.XPath(name), file);
        return new XElement(XDocument.Load(file).Descendants("AddOnInstructionDefinition").First(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name)));
    }

    static XElement Canonical(XElement value, bool canonicalLogic)
    {
        var copy = new XElement(value);
        copy.DescendantsAndSelf().Attributes("Use").Remove();
        if (copy.Name == "AddOnInstructionDefinition") { copy.Attribute("EditedDate")?.Remove(); copy.Attribute("EditedBy")?.Remove(); }
        if (canonicalLogic) foreach (var text in copy.Descendants("Text").Where(e => e.Parent?.Name == "Rung")) text.Value = RungText.CanonicalText(text.Value);
        foreach (var element in copy.DescendantsAndSelf().Where(e => !e.HasElements).ToList()) element.Value = element.Value;
        foreach (var content in copy.Descendants("RLLContent").Where(e => !e.Elements().Any()).ToList()) content.Remove();
        return copy;
    }

    internal static IReadOnlyList<string> Differences(XElement expected, XElement actual, bool canonicalLogic = false)
    {
        var differences = new List<string>();
        void Visit(XElement left, XElement right, string path)
        {
            if (left.Name != right.Name) { differences.Add(path + ":element-name"); return; }
            foreach (var name in left.Attributes().Select(a => a.Name).Union(right.Attributes().Select(a => a.Name)))
                if ((string?)left.Attribute(name) != (string?)right.Attribute(name)) differences.Add(path + "/@" + name);
            var a = left.Elements().ToList(); var b = right.Elements().ToList();
            if (a.Count != b.Count) { differences.Add(path + ":child-count"); return; }
            if (a.Count == 0 && left.Value != right.Value) differences.Add(path + ":value");
            if (a.Count > 0)
            {
                var leftText = string.Concat(left.Nodes().OfType<XText>().Where(t => !string.IsNullOrWhiteSpace(t.Value)).Select(t => t.Value));
                var rightText = string.Concat(right.Nodes().OfType<XText>().Where(t => !string.IsNullOrWhiteSpace(t.Value)).Select(t => t.Value));
                if (leftText != rightText) differences.Add(path + ":mixed-text");
            }
            for (int i = 0; i < a.Count; i++) Visit(a[i], b[i], path + "/" + a[i].Name + "[" + ((string?)a[i].Attribute("Name") ?? (string?)a[i].Attribute("Number") ?? i.ToString()) + "]");
        }
        Visit(Canonical(expected, canonicalLogic), Canonical(actual, canonicalLogic), expected.Name.LocalName);
        return differences;
    }

    static List<InstanceState> Instances(ProjectModel model, string name)
    {
        bool ContainsInstance(XElement tag) => ProjectModel.Cmp.Equals((string?)tag.Attribute("DataType"), name) ||
            tag.Descendants().Any(e => ProjectModel.Cmp.Equals((string?)e.Attribute("DataType"), name));
        var controller = model.Doc.Root!.Element("Controller")!;
        var items = controller.Elements("Tags").Elements("Tag").Where(ContainsInstance).Select(t => new InstanceState(null, (string)t.Attribute("Name")!, new XElement(t))).ToList();
        foreach (var program in controller.Elements("Programs").Elements("Program"))
            items.AddRange(program.Elements("Tags").Elements("Tag").Where(ContainsInstance).Select(t => new InstanceState((string)program.Attribute("Name")!, (string)t.Attribute("Name")!, new XElement(t))));
        return items;
    }

    internal static List<XElement> OuterDefinitions(ProjectModel model, string name) => AoiBuilder.Definitions(model)
        .Where(a => !ProjectModel.Cmp.Equals((string?)a.Attribute("Name"), name) && a.Elements("LocalTags").Elements("LocalTag")
            .Any(tag => ProjectModel.Cmp.Equals((string?)tag.Attribute("DataType"), name) || tag.Descendants().Any(e => ProjectModel.Cmp.Equals((string?)e.Attribute("DataType"), name))))
        .Select(a => new XElement(a)).ToList();

    static XElement? FindInstance(ProjectModel model, InstanceState state)
    {
        var controller = model.Doc.Root!.Element("Controller")!;
        var owner = state.Program is null ? controller : controller.Elements("Programs").Elements("Program").FirstOrDefault(p => ProjectModel.Cmp.Equals((string?)p.Attribute("Name"), state.Program));
        return owner?.Elements("Tags").Elements("Tag").FirstOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), state.Name));
    }

    static List<string> InstanceDifferences(IEnumerable<InstanceState> before, ProjectModel after) => before.SelectMany(state =>
    {
        var actual = FindInstance(after, state);
        return actual is null ? new[] { (state.Program ?? "Controller") + "/" + state.Name + ":missing" } :
            Differences(state.Tag, actual).Select(path => (state.Program ?? "Controller") + "/" + state.Name + "/" + path);
    }).ToList();

    internal static XDocument InstanceDocument(ProjectModel model, IEnumerable<InstanceState> states)
    {
        var controller = new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", model.ControllerName));
        foreach (var group in states.GroupBy(s => s.Program, StringComparer.OrdinalIgnoreCase))
        {
            var tags = new XElement("Tags", new XAttribute("Use", "Context"), group.Select(state => { var tag = new XElement(state.Tag); tag.SetAttributeValue("Use", "Target"); return tag; }));
            if (group.Key is null) controller.Add(tags);
            else
            {
                var programs = controller.Element("Programs"); if (programs is null) { programs = new XElement("Programs", new XAttribute("Use", "Context")); controller.Add(programs); }
                programs.Add(new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", group.Key), tags));
            }
        }
        return new XDocument(new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", model.SoftwareRevision), new XAttribute("TargetType", "Controller"), new XAttribute("ContainsContext", "true"), controller));
    }

    internal static async Task<OverwriteProof> OverwriteDefinition(Session s, ProjectModel model, XElement before, XElement desired,
#if B1B_STAGE
        Func<Task>? afterImport = null,
#endif
        Func<XElement, IEnumerable<string>>? extraVerify = null)
    {
        AoiBuilder.EnsureEditable(before);
        var name = (string)before.Attribute("Name")!;
        s.InvalidateModel(); model = await s.ModelAsync();
        var instances = Instances(model, name);
        var outers = OuterDefinitions(model, name);
        foreach (var outer in outers) AoiBuilder.EnsureEditable(outer);
        XDocument DefinitionsDocument(IEnumerable<XElement> definitions)
        {
            var copies = definitions.Select(definition => { var copy = new XElement(definition); copy.SetAttributeValue("Use", "Target"); return copy; });
            return new XDocument(new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", model.SoftwareRevision), new XAttribute("TargetType", "Controller"), new XAttribute("ContainsContext", "true"),
                new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", model.ControllerName), new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"), copies))));
        }
        var snapshots = Path.Combine(s.WorkDir, "aoi_before_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(snapshots);
        L5xBuilder.Save(DefinitionsDocument([before]), Path.Combine(snapshots, "definition.L5X"));
        L5xBuilder.Save(DefinitionsDocument(outers), Path.Combine(snapshots, "outer_definitions.L5X"));
        L5xBuilder.Save(InstanceDocument(model, instances), Path.Combine(snapshots, "instances.L5X"));
        async Task Import(IEnumerable<XElement> definitions, string prefix)
        {
            var file = s.NewWorkFile(prefix); L5xBuilder.Save(DefinitionsDocument(definitions), file);
            await s.RequireProject().PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
            s.InvalidateModel();
        }
        List<string> OuterDifferences(ProjectModel after) => outers.SelectMany(outer =>
        {
            var actual = AoiBuilder.Definitions(after).FirstOrDefault(a => ProjectModel.Cmp.Equals((string?)a.Attribute("Name"), (string?)outer.Attribute("Name")));
            return actual is null ? new[] { "外层AOI缺失：" + (string?)outer.Attribute("Name") } : Differences(outer, actual).Select(path => "外层AOI/" + (string?)outer.Attribute("Name") + "/" + path);
        }).ToList();
        try
        {
            await Import([desired], "aoi_definition_overwrite");
#if B1B_STAGE
            if (afterImport is not null) { await afterImport(); s.InvalidateModel(); }
#endif
            var actual = await ExportDefinition(s, name);
            var after = await s.ModelAsync();
            var differences = Differences(desired, actual, canonicalLogic: true).Concat(InstanceDifferences(instances, after)).Concat(OuterDifferences(after)).Concat(extraVerify?.Invoke(actual) ?? []).ToList();
            if (differences.Count > 0) throw new UserError("AOI 覆盖后非目标内容或回读校验不一致：" + J.S(differences.Take(30)));
            return new(actual, instances.Count, outers.Count, snapshots);
        }
        catch (Exception original)
        {
            if (original.Message.Contains("IMPORT_ABORTED_NO_CHANGES", StringComparison.OrdinalIgnoreCase))
            {
                s.InvalidateModel();
                var unchanged = await s.ModelAsync();
                if (Differences(before, await ExportDefinition(s, name)).Count == 0 && InstanceDifferences(instances, unchanged).Count == 0 && OuterDifferences(unchanged).Count == 0)
                    throw new UserError("SDK 拒绝导入且已核对未变化，未重复覆盖。快照：" + snapshots + "；原错误：" + original.Message);
            }
            try
            {
                await Import(new[] { before }.Concat(outers), "aoi_definition_rollback");
                var state = await s.ModelAsync();
                var changed = instances.Where(item => FindInstance(state, item) is not { } tag || Differences(item.Tag, tag).Count > 0).ToList();
                if (changed.Count > 0)
                {
                    var file = s.NewWorkFile("aoi_instance_rollback"); L5xBuilder.Save(InstanceDocument(model, changed), file);
                    await s.RequireProject().PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
                    s.InvalidateModel();
                }
                var restored = await s.ModelAsync();
                var differences = Differences(before, await ExportDefinition(s, name)).Concat(InstanceDifferences(instances, restored)).Concat(OuterDifferences(restored)).ToList();
                if (differences.Count > 0) throw new UserError("回滚后仍不一致：" + J.S(differences.Take(30)));
            }
            catch (Exception rollback)
            {
                s.MarkChanged("aoi-rollback-failed", null, name, "inspect resident state");
                throw new UserError("AOI 覆盖失败且回滚失败；工程需人工核对。快照：" + snapshots + "；原错误：" + original.Message + "；回滚错误：" + rollback.Message);
            }
            throw new UserError("AOI 覆盖失败，rollback=succeeded，定义、外层默认值与实例已恢复。快照：" + snapshots + "；原错误：" + original.Message);
        }
    }

    [McpServerTool(Name = "WriteAoiRungs"), Description("按 append/insert/replace/delete 编辑 AOI 内 RLL。实际方法 aoi-definition-overwrite：导出后修改指定梯级，以整 AOI 定义 Use=Target 覆盖；核对非目标内容和实例数据，不一致恢复原定义及实例并报错。position/count 从0起，默认Logic。")]
    public static Task<CallToolResult> WriteAoiRungs(Session s, string aoi, string? rungs = null, string routine = "Logic", string mode = "append", int position = 0, int count = 1) => Tool.Run(s, nameof(WriteAoiRungs), async p =>
    {
        Ops.RequireName(aoi, "AOI 名"); Ops.RequireName(routine, "例程名");
        var model = await s.ModelAsync(); var definition = AoiBuilder.Definition(model, aoi); AoiBuilder.EnsureEditable(definition);
        var originalDefinition = await ExportDefinition(s, aoi);
        var before = originalDefinition.Elements("Routines").Elements("Routine").FirstOrDefault(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)) ?? throw new UserError("例程不存在");
        if ((string?)before.Attribute("Type") != "RLL") throw new UserError("目标不是 RLL 例程");
        var originalRungs = before.Elements("RLLContent").Elements("Rung").ToList();
        var total = originalRungs.Count;
        var specs = WriteTools.ParseRungs(rungs); mode = mode.ToLowerInvariant();
        if (mode is not ("append" or "insert" or "replace" or "delete")) throw new UserError("未知 mode");
        if (mode == "append") position = total;
        if (position < 0 || position > total || mode is "replace" or "delete" && (count < 1 || position + count > total)) throw new UserError("梯级范围越界");
        if (mode == "delete") specs.Clear(); else if (specs.Count == 0) throw new UserError("rungs 为空");
        var signatures = RungText.AoiSignatures(model);
        foreach (var spec in specs)
        {
            var parsed = RungText.Validate(L5xBuilder.NormalizeRung(spec.Text), signatures, RungText.Revision(model));
            if (parsed.Errors.Count > 0) throw new UserError("RLL 预检失败：" + J.S(parsed.Errors));
        }
        var replacement = mode is "replace" or "delete" ? count : 0;
        var language = AoiBuilder.DocumentLanguage(model);
        var elements = specs.Select((spec, index) => new XElement("Rung", new XAttribute("Number", index), new XAttribute("Type", "N"),
            spec.Comment is null ? null : AoiBuilder.RungComment(spec.Comment, language), new XElement("Text", new XCData(L5xBuilder.NormalizeRung(spec.Text)))));
        var desired = new XElement(originalDefinition);
        var desiredRoutine = desired.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine));
        var content = desiredRoutine.Element("RLLContent"); if (content is null) { content = new XElement("RLLContent"); desiredRoutine.Add(content); }
        var next = originalRungs.Take(position).Select(r => new XElement(r)).Concat(elements).Concat(originalRungs.Skip(position + replacement).Select(r => new XElement(r))).ToList();
        for (int i = 0; i < next.Count; i++) next[i].SetAttributeValue("Number", i);
        content.ReplaceNodes(next);
        var proof = await OverwriteDefinition(s, model, originalDefinition, desired, extraVerify: actual =>
        {
            var differences = new List<string>();
            var actualRoutine = actual.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine));
            var actualRungs = actualRoutine.Elements("RLLContent").Elements("Rung").ToList();
            for (int i = 0; i < originalRungs.Count; i++)
            {
                if (i >= position && i < position + replacement) continue;
                int destination = i < position ? i : i + specs.Count - replacement;
                var expected = new XElement(originalRungs[i]); expected.SetAttributeValue("Number", destination);
                if (destination >= actualRungs.Count) differences.Add("非目标梯级缺失：" + destination);
                else differences.AddRange(Differences(expected, actualRungs[destination]).Select(path => "非目标梯级/" + path));
            }
            foreach (var other in originalDefinition.Elements("Routines").Elements("Routine").Where(r => !ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)))
            {
                var actualOther = actual.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), (string?)other.Attribute("Name")));
                differences.AddRange(Differences(other, actualOther).Select(path => "其他例程/" + path));
            }
            return differences;
        });
        s.MarkChanged("aoi-rungs", null, aoi + "/" + routine, $"{mode}@{position}");
        var after = proof.Definition.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)); var back = after.Elements("RLLContent").Elements("Rung").ToList();
        return new { aoi, routine, mode, method = "aoi-definition-overwrite", nonTargetVerified = true, instanceValuesPreserved = true, instanceTagsChecked = proof.InstanceTagsChecked,
            outerDefinitionsChecked = proof.OuterDefinitionsChecked, snapshotDirectory = proof.SnapshotDirectory,
            before = total, after = back.Count, written = back.Skip(position).Take(specs.Count).Select(g => new { n = (int?)g.Attribute("Number"),
                text = g.Element("Text")?.Value, comment = AoiBuilder.ReadDocumentText(g.Element("Comment"), language) }) };
    });

    [McpServerTool(Name = "SetRungComment"), Description("仅修改指定RLL注释，program/aoi二选一。AOI采用aoi-definition-overwrite并核对非目标内容/实例值，异常回滚；程序使用梯级接口。null/空白清除注释，多语言拒绝，逻辑原文不变。")]
    public static Task<CallToolResult> SetRungComment(Session s, string routine, int rung, string? comment = null, string? program = null, string? aoi = null) => Tool.Run(s, nameof(SetRungComment), async p =>
    {
        if ((program is null) == (aoi is null)) throw new UserError("program/aoi 必须且只能指定一个");
        Ops.RequireName(program ?? aoi!, "所属对象名"); Ops.RequireName(routine, "例程名");
        var model = await s.ModelAsync(); if (aoi is not null) AoiBuilder.EnsureEditable(AoiBuilder.Definition(model, aoi));
        if (aoi is not null)
        {
            var original = await ExportDefinition(s, aoi);
            var desired = new XElement(original);
            var target = desired.Elements("Routines").Elements("Routine").FirstOrDefault(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)) ?? throw new UserError("例程不存在");
            if ((string?)target.Attribute("Type") != "RLL") throw new UserError("目标不是RLL例程");
            var allRungs = target.Elements("RLLContent").Elements("Rung").ToList();
            var selected = allRungs.FirstOrDefault(r => (int?)r.Attribute("Number") == rung) ?? throw new UserError("梯级不存在");
            if (selected.Element("Comment")?.HasElements == true || selected.Descendants().Any(e => e.Name.LocalName.StartsWith("LocalizedComment", StringComparison.OrdinalIgnoreCase))) throw new UserError("多语言注释不允许由单语言工具覆盖");
            var logic = allRungs.Select(r => r.Element("Text")?.Value).ToList();
            selected.Element("Comment")?.Remove();
            if (!string.IsNullOrWhiteSpace(comment)) selected.AddFirst(AoiBuilder.RungComment(comment, AoiBuilder.DocumentLanguage(model)));
            var proof = await OverwriteDefinition(s, model, original, desired, extraVerify: actual =>
            {
                var texts = actual.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)).Elements("RLLContent").Elements("Rung").Select(r => r.Element("Text")?.Value);
                var differences = logic.SequenceEqual(texts) ? new List<string>() : new List<string> { "注释改写导致逻辑原文变化" };
                foreach (var other in original.Elements("Routines").Elements("Routine").Where(r => !ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine)))
                {
                    var actualOther = actual.Elements("Routines").Elements("Routine").Single(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), (string?)other.Attribute("Name")));
                    differences.AddRange(Differences(other, actualOther));
                }
                return differences;
            });
            s.MarkChanged("rung-comment", null, aoi + "/" + routine, rung.ToString());
            return new { aoi, routine, rung, method = "aoi-definition-overwrite", nonTargetVerified = true, instanceValuesPreserved = true,
                instanceTagsChecked = proof.InstanceTagsChecked, outerDefinitionsChecked = proof.OuterDefinitionsChecked, snapshotDirectory = proof.SnapshotDirectory, logicUnchanged = true, comment };
        }
        var path = aoi is null ? Ops.RoutineXPath(program!, routine) : AoiBuilder.RoutineXPath(aoi, routine);
        var before = await ExportRoutine(s, path, routine);
        if ((string?)before.Attribute("Type") != "RLL") throw new UserError("目标不是 RLL 例程");
        var all = before.Elements("RLLContent").Elements("Rung").ToList();
        var index = all.FindIndex(g => (int?)g.Attribute("Number") == rung); if (index < 0) throw new UserError("梯级不存在");
        if (all[index].Element("Comment")?.HasElements == true || all[index].Descendants().Any(e => e.Name.LocalName.StartsWith("LocalizedComment", StringComparison.OrdinalIgnoreCase))) throw new UserError("目标含多语言注释，单语言工具不允许覆盖；请使用支持多语言的编辑流程");
        var originalTexts = all.Select(g => g.Element("Text")?.Value).ToList();
        var changed = new XElement(all[index]); changed.SetAttributeValue("Use", "Target"); changed.SetAttributeValue("Number", 0); changed.Element("Comment")?.Remove();
        if (!string.IsNullOrWhiteSpace(comment)) changed.AddFirst(new XElement("Comment", new XCData(comment)));
        var file = s.NewWorkFile("rung_comment"); L5xBuilder.Save(RungDocument(model, program!, routine, [changed]), file);
        await p!.PartialImportRungsFromXmlFileAsync(path, (uint)index, 1, file, PartialImportOption.AcceptEdits);
        s.MarkChanged("rung-comment", program, aoi is null ? routine : aoi + "/" + routine, rung.ToString());
        var after = await ExportRoutine(s, path, routine); var back = after.Elements("RLLContent").Elements("Rung").ToList();
        if (!originalTexts.SequenceEqual(back.Select(g => g.Element("Text")?.Value))) throw new UserError("注释写入后发现逻辑原文变化");
        if ((back[index].Element("Comment")?.Value.Trim() ?? "") != (comment?.Trim() ?? "")) throw new UserError("梯级注释回读不符");
        return new { program, aoi, routine, rung, comment = back[index].Element("Comment")?.Value, logicUnchanged = true };
    });
}
