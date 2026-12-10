using System.ComponentModel;
using System.Globalization;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class AlarmTools
{
    [McpServerTool(Name = "ListAlarms", ReadOnly = true), Description("列出工程中所有报警：UDT 级报警定义（AlarmDefinitions）、基于标签的报警（Tag AlarmConditions）及指令报警（ALARM_DIGITAL / ALARM_ANALOG 标签）。")]
    public static Task<CallToolResult> ListAlarms(Session s) => Tool.Run(s, nameof(ListAlarms), async _ =>
    {
        var m = await s.ModelAsync();
        var c = m.Doc.Root!.Element("Controller")!;

        var dtAlarms = c.Elements("AlarmDefinitions").Elements("DatatypeAlarmDefinition").Select(d => new
        {
            dataType = (string?)d.Attribute("Name"),
            members = d.Elements("MemberAlarmDefinition").Select(ReadAlarmElement).ToList(),
        }).ToList();

        var tagAlarms = new List<object>();
        void CollectTagAlarms(IEnumerable<XElement>? tags, string scope)
        {
            foreach (var t in tags ?? [])
            {
                var conds = t.Element("AlarmConditions")?.Elements("AlarmCondition").ToList();
                if (conds is { Count: > 0 })
                    tagAlarms.Add(new { scope, tag = (string?)t.Attribute("Name"), dataType = (string?)t.Attribute("DataType"), conditions = conds.Select(ReadAlarmElement).ToList() });
            }
        }
        CollectTagAlarms(c.Element("Tags")?.Elements("Tag"), "Controller");
        foreach (var pr in c.Elements("Programs").Elements("Program"))
            CollectTagAlarms(pr.Element("Tags")?.Elements("Tag"), "Program:" + (string?)pr.Attribute("Name"));

        var instrAlarms = c.Element("Tags")?.Elements("Tag")
            .Where(t => ((string?)t.Attribute("DataType")) is "ALARM_DIGITAL" or "ALARM_ANALOG")
            .Select(t =>
            {
                var ad = t.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Alarm")?.Elements().FirstOrDefault();
                return new
                {
                    tag = (string?)t.Attribute("Name"),
                    dataType = (string?)t.Attribute("DataType"),
                    description = t.Element("Description")?.Value.Trim(),
                    parameters = ad?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value),
                };
            }).ToList() ?? [];

        return new
        {
            counts = new { dataTypeAlarms = dtAlarms.Count, tagAlarms = tagAlarms.Count, instructionAlarms = instrAlarms.Count },
            dataTypeAlarms = dtAlarms,
            tagAlarms,
            instructionAlarms = instrAlarms,
        };
    });

    static object ReadAlarmElement(XElement el)
    {
        var msgs = el.Element("AlarmConfig")?.Element("Messages")?.Elements("Message")
            .SelectMany(msg => msg.Elements("Text").Select(t => new { lang = (string?)t.Attribute("Lang") ?? "default", text = t.Value.Trim() }))
            .ToList();
        return new
        {
            name = (string?)el.Attribute("Name"),
            input = (string?)el.Attribute("Input"),
            conditionType = (string?)el.Attribute("ConditionType"),
            limit = (string?)el.Attribute("Limit"),
            severity = (string?)el.Attribute("Severity"),
            onDelay = (string?)el.Attribute("OnDelay"),
            offDelay = (string?)el.Attribute("OffDelay"),
            deadband = (string?)el.Attribute("Deadband"),
            ackRequired = (string?)el.Attribute("AckRequired"),
            latched = (string?)el.Attribute("Latched"),
            expression = (string?)el.Attribute("Expression"),
            messages = msgs,
        };
    }

    [McpServerTool(Name = "ConfigureDataTypeAlarm"), Description("""
        在 UDT 上定义基于类型的报警（AlarmDefinitions/DatatypeAlarmDefinition）。
        alarms 是 JSON 数组：[{"name":"MotorFault","input":".Fault","conditionType":"TRIP","severity":800,"message":"Motor fault"}]。
        支持 ConditionType：TRIP/EQ/NEQ/HI/HIHI/LO/LOLO/DEV_HI/DEV_LO/ROC_POS/ROC_NEG；severity 1..1000。
        """)]
    public static Task<CallToolResult> ConfigureDataTypeAlarm(Session s,
        [Description("已有 UDT 名")] string dataType,
        [Description("报警定义 JSON 数组")] string alarms) => Tool.Run(s, nameof(ConfigureDataTypeAlarm), async _ =>
    {
        var specs = J.Parse<List<AlarmConditionSpec>>(alarms, "alarms");
        if (specs.Count == 0) throw new UserError("alarms 为空");
        var m = await s.ModelAsync();
        var dt = m.FindDataType(dataType) ?? throw new UserError($"找不到 UDT {dataType}");
        var dup = specs.GroupBy(x => x.Name, ProjectModel.Cmp).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) throw new UserError($"alarms 里重名：{string.Join(", ", dup)}");

        foreach (var sp in specs)
        {
            Ops.RequireName(sp.Name, "报警名");
            if (string.IsNullOrWhiteSpace(sp.Input)) throw new UserError($"UDT 报警 {sp.Name} 缺 input（成员名，如 .Fault）");
            var memberName = sp.Input.Trim().TrimStart('.').Split('.', '[')[0];
            if (!dt.Members.Any(x => !x.Hidden && ProjectModel.Cmp.Equals(x.Name, memberName)))
                throw new UserError($"UDT {dt.Name} 中不存在成员 {memberName}");
        }

        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.DataTypeAlarmDefinition(dt.Name, specs), "dtalarm");
        s.MarkChanged("dataTypeAlarm", null, null, dt.Name);

        var m2 = await s.ModelAsync();
        var def = m2.Doc.Root!.Element("Controller")?.Elements("AlarmDefinitions").Elements("DatatypeAlarmDefinition")
            .FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), dt.Name))
            ?? throw new UserError($"导入报成功但回读找不到 UDT {dt.Name} 的报警定义");
        return new { dataType = dt.Name, count = def.Elements("MemberAlarmDefinition").Count(), alarms = def.Elements("MemberAlarmDefinition").Select(ReadAlarmElement).ToList(), r };
    });

    [McpServerTool(Name = "ConfigureTagAlarm"), Description("""
        在已有标签上配置基于标签的报警（Tag-Based Alarm，支持数字 TRIP 与模拟 HI/HIHI/LO/LOLO 等）。
        conditionType：TRIP/EQ/NEQ/HI/HIHI/LO/LOLO/DEV_HI/DEV_LO/ROC_POS/ROC_NEG；severity 1..1000。
        1769-L33ER 的 V37 SDK 拒绝配置型 Tag-Based Alarm。CompactLogix 5370 的数字报警可通过 ConfigureInstructionAlarm 建立 ALMD 实例，再写入 ALMD 指令。
        """)]
    public static Task<CallToolResult> ConfigureTagAlarm(Session s,
        [Description("已有标签名")] string tagName,
        [Description("报警名（Logix 标识符）")] string alarmName,
        [Description("ConditionType，如 TRIP / HI / HIHI / LO")] string conditionType = "TRIP",
        [Description("触发限值（模拟量用）")] double limit = 0.0,
        [Description("严重度 1..1000")] int severity = 500,
        [Description("可选：位或成员路径，如 .0 或 .Speed；标量标签可空")] string? input = null,
        [Description("报警消息文本")] string? message = null,
        [Description("消息语言，默认 en-US")] string lang = "en-US",
        [Description("开延时 ms")] int onDelay = 0,
        [Description("关延时 ms")] int offDelay = 0,
        [Description("死区")] double deadband = 0.0,
        [Description("是否需确认")] bool ackRequired = true,
        [Description("是否锁存")] bool latched = false,
        [Description("程序名；空=控制器标签")] string? program = null) => Tool.Run(s, nameof(ConfigureTagAlarm), async p =>
    {
        Ops.RequireName(alarmName, "报警名");
        var m = await s.ModelAsync();
        var t = (program is null ? m.FindControllerTag(tagName) : m.FindProgram(program)?.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, tagName)))
            ?? throw new UserError($"找不到标签 {tagName}");
        if (t.TagType.Equals("Alias", StringComparison.OrdinalIgnoreCase)) throw new UserError($"别名标签 {tagName} 不能直接挂 Tag-Based 报警，请挂到基标签 {t.AliasFor}");

        var spec = new AlarmConditionSpec(alarmName, input ?? "", conditionType, limit, severity, onDelay, offDelay, deadband, ackRequired, latched, null, message, lang);
        var condEl = L5xBuilder.BuildTagAlarmCondition(spec, t.Name);

        var file = s.NewWorkFile("tagalarm");
        await p!.PartialExportToXmlFileAsync(WriteTools.TagPath(t.Name, program), file);
        var d = XDocument.Load(file);
        var tagEl = d.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), t.Name));
        var acs = tagEl.Element("AlarmConditions");
        if (acs is null)
        {
            acs = new XElement("AlarmConditions");
            // 放在 Data 之前
            var dataEl = tagEl.Elements("Data").FirstOrDefault();
            if (dataEl is not null) dataEl.AddBeforeSelf(acs); else tagEl.Add(acs);
        }
        acs.Elements("AlarmCondition").Where(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), alarmName)).Remove();
        acs.Add(condEl);

        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("tagAlarm", program, null, $"{t.Name}.{alarmName}");

        var m2 = await s.ModelAsync();
        var c2 = m2.Doc.Root!.Element("Controller")!;
        var parentTags = program is null ? c2.Element("Tags") : c2.Elements("Programs").Elements("Program").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), program))?.Element("Tags");
        var tagEl2 = parentTags?.Elements("Tag").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), t.Name));
        var hit = tagEl2?.Element("AlarmConditions")?.Elements("AlarmCondition").FirstOrDefault(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), alarmName))
            ?? throw new UserError($"导入报成功但回读找不到标签报警 {t.Name}.{alarmName}");
        return new { tag = t.Name, scope = program ?? "Controller", alarm = ReadAlarmElement(hit) };
    });

    [McpServerTool(Name = "ConfigureInstructionAlarm"), Description("""
        新建或配置指令报警标签（ALMD = ALARM_DIGITAL；ALMA = ALARM_ANALOG）的参数。
        parameters 是 JSON 对象，如 ALMD：{"Severity":"800","MinDurationPRE":"1000","AckRequired":"true","Latched":"true"}；
        ALMA：{"HHEnabled":"true","HHLimit":"90.0","HHSeverity":"900","HEnabled":"true","HLimit":"75.0","HSeverity":"500","Deadband":"1.5"}。
        配置实例后还要写指令。RLL 示例：XIC(AlarmCondition)ALMD(AlarmInstance,0,0,0,0);
        """)]
    public static Task<CallToolResult> ConfigureInstructionAlarm(Session s,
        [Description("报警标签名")] string name,
        [Description("ALARM_DIGITAL(ALMD) 或 ALARM_ANALOG(ALMA)")] string alarmType,
        [Description("参数 JSON 对象，如 {\"Severity\":\"800\"}")] string parameters,
        [Description("描述，可空")] string? description = null) => Tool.Run(s, nameof(ConfigureInstructionAlarm), async _ =>
    {
        Ops.RequireName(name, "报警标签名");
        var map = J.Parse<Dictionary<string, string>>(parameters, "parameters");
        if (map.Count == 0) throw new UserError("parameters 为空");
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.InstructionAlarmTag(name, alarmType, map, description), "instralarm");
        s.MarkChanged("instructionAlarm", null, null, $"{name}:{alarmType}");

        var m2 = await s.ModelAsync();
        var tagEl = m2.Doc.Root!.Element("Controller")?.Element("Tags")?.Elements("Tag")
            .FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name))
            ?? throw new UserError($"导入报成功但回读找不到报警标签 {name}");
        var ad = tagEl.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Alarm")?.Elements().FirstOrDefault();
        return new
        {
            tag = name,
            dataType = (string?)tagEl.Attribute("DataType"),
            configuredParams = map.Keys.ToDictionary(k => k, k => ad?.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(k, StringComparison.OrdinalIgnoreCase))?.Value),
            r,
        };
    });
}
