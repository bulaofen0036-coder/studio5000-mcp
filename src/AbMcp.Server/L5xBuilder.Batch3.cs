// Batch 3 扩展：报警（Tag-Based / DataType / ALMD / ALMA）与多语言文档 L5X 构建辅助。
using System.Globalization;
using System.Xml.Linq;

namespace AbMcp.Server;

public sealed record AlarmConditionSpec(
    string Name,
    string Input,                  // 如 ".0"、".Fault"、""（标量标签自身可为空或省略）
    string ConditionType = "TRIP", // TRIP / EQ / NEQ / HI / HIHI / LO / LOLO / DEV_HI / DEV_LO / ROC_POS / ROC_NEG
    double Limit = 0.0,
    int Severity = 500,            // 1..1000
    int OnDelay = 0,
    int OffDelay = 0,
    double Deadband = 0.0,
    bool AckRequired = true,
    bool Latched = false,
    string? Expression = null,
    string? Message = null,
    string Lang = "en-US");

public sealed partial class L5xBuilder
{
    public static readonly HashSet<string> ValidAlarmConditionTypes = new(StringComparer.OrdinalIgnoreCase)
        { "TRIP", "EQ", "NEQ", "HI", "HIHI", "LO", "LOLO", "DEV_HI", "DEV_LO", "ROC_POS", "ROC_NEG" };

    public static string NormalizeAlarmConditionType(string raw)
    {
        var hit = ValidAlarmConditionTypes.FirstOrDefault(x => x.Equals(raw.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new UserError($"非法 ConditionType「{raw}」，允许：{string.Join(" / ", ValidAlarmConditionTypes)}");
    }

    public static string DefaultAlarmExpression(string conditionType) => conditionType.ToUpperInvariant() switch
    {
        "TRIP" => "= 1",
        "EQ" => "=",
        "NEQ" => "<>",
        "HI" or "HIHI" => ">=",
        "LO" or "LOLO" => "<=",
        "DEV_HI" => "+",
        "DEV_LO" => "-",
        "ROC_POS" => ">=",
        "ROC_NEG" => "<=",
        _ => "= 1",
    };

    public static XElement BuildAlarmConfig(string? message, string lang = "en-US", string messageType = "ADM")
    {
        var msgs = new XElement("Messages");
        if (!string.IsNullOrEmpty(message))
        {
            msgs.Add(new XElement("Message", new XAttribute("Type", messageType),
                new XElement("Text", new XAttribute("Lang", lang), new XCData(message))));
        }
        return new XElement("AlarmConfig", msgs);
    }

    /// <summary>构造 UDT 级报警定义（DatatypeAlarmDefinition / MemberAlarmDefinition）。</summary>
    public XDocument DataTypeAlarmDefinition(string dataTypeName, IEnumerable<AlarmConditionSpec> defs)
    {
        var inv = CultureInfo.InvariantCulture;
        var dtDef = new XElement("DatatypeAlarmDefinition", new XAttribute("Use", "Target"), new XAttribute("Name", dataTypeName));
        int order = 0;
        foreach (var d in defs)
        {
            var ct = NormalizeAlarmConditionType(d.ConditionType);
            if (d.Severity is < 1 or > 1000) throw new UserError($"Severity={d.Severity} 越界（允许 1..1000）");
            if (d.OnDelay < 0 || d.OffDelay < 0) throw new UserError("OnDelay/OffDelay 不能为负");
            var input = string.IsNullOrWhiteSpace(d.Input) ? throw new UserError($"UDT 报警 {d.Name} 必须指定成员 input（如 .Fault 或 Fault）") : NormalizeCommentOperand(d.Input);
            var el = new XElement("MemberAlarmDefinition",
                new XAttribute("Name", d.Name),
                new XAttribute("Input", input),
                new XAttribute("ConditionType", ct),
                new XAttribute("Limit", d.Limit.ToString(inv)),
                new XAttribute("Severity", d.Severity),
                new XAttribute("OnDelay", d.OnDelay),
                new XAttribute("OffDelay", d.OffDelay),
                new XAttribute("ShelveDuration", 0),
                new XAttribute("MaxShelveDuration", 0),
                new XAttribute("Deadband", d.Deadband.ToString(inv)),
                new XAttribute("Required", "false"),
                new XAttribute("AlarmSetOperIncluded", "true"),
                new XAttribute("AlarmSetRollupIncluded", "true"),
                new XAttribute("AckRequired", d.AckRequired ? "true" : "false"),
                new XAttribute("Latched", d.Latched ? "true" : "false"),
                new XAttribute("EvaluationOrder", order++),
                new XAttribute("Expression", string.IsNullOrWhiteSpace(d.Expression) ? DefaultAlarmExpression(ct) : d.Expression.Trim()),
                BuildAlarmConfig(d.Message, d.Lang));
            dtDef.Add(el);
        }
        return Doc("Controller", Ctx("AlarmDefinitions", dtDef));
    }

    /// <summary>构造标签级报警条件元素（用于嵌入 Tag/AlarmConditions）。</summary>
    public static XElement BuildTagAlarmCondition(AlarmConditionSpec d, string tagName, int evaluationOrder = 0)
    {
        var inv = CultureInfo.InvariantCulture;
        var ct = NormalizeAlarmConditionType(d.ConditionType);
        if (d.Severity is < 1 or > 1000) throw new UserError($"Severity={d.Severity} 越界（允许 1..1000）");
        if (d.OnDelay < 0 || d.OffDelay < 0) throw new UserError("OnDelay/OffDelay 不能为负");
        var inputAttr = string.IsNullOrWhiteSpace(d.Input)
            ? tagName
            : (d.Input.Trim().StartsWith(tagName, StringComparison.OrdinalIgnoreCase) ? d.Input.Trim() : tagName + NormalizeCommentOperand(d.Input));
        var el = new XElement("AlarmCondition",
            new XAttribute("Name", d.Name),
            new XAttribute("Input", inputAttr),
            new XAttribute("ConditionType", ct),
            new XAttribute("Limit", d.Limit.ToString(inv)),
            new XAttribute("Severity", d.Severity),
            new XAttribute("OnDelay", d.OnDelay),
            new XAttribute("OffDelay", d.OffDelay),
            new XAttribute("ShelveDuration", 0),
            new XAttribute("MaxShelveDuration", 0),
            new XAttribute("Deadband", d.Deadband.ToString(inv)),
            new XAttribute("Used", "true"),
            new XAttribute("InFault", "false"),
            new XAttribute("AckRequired", d.AckRequired ? "true" : "false"),
            new XAttribute("Latched", d.Latched ? "true" : "false"),
            BuildAlarmConfig(d.Message, d.Lang, "CAM"));
        el.SetAttributeValue("Expression", string.IsNullOrWhiteSpace(d.Expression) ? DefaultAlarmExpression(ct) : d.Expression.Trim());
        return el;
    }

    /// <summary>构造 ALARM_DIGITAL（ALMD）或 ALARM_ANALOG（ALMA）控制器标签片段。</summary>
    public XDocument InstructionAlarmTag(string name, string alarmType, Dictionary<string, string> parameters, string? description)
    {
        var isDigital = alarmType.Equals("ALARM_DIGITAL", StringComparison.OrdinalIgnoreCase) || alarmType.Equals("ALMD", StringComparison.OrdinalIgnoreCase);
        var isAnalog = alarmType.Equals("ALARM_ANALOG", StringComparison.OrdinalIgnoreCase) || alarmType.Equals("ALMA", StringComparison.OrdinalIgnoreCase);
        if (!isDigital && !isAnalog) throw new UserError($"alarmType 只能是 ALARM_DIGITAL/ALMD 或 ALARM_ANALOG/ALMA，实际「{alarmType}」");

        var dt = isDigital ? "ALARM_DIGITAL" : "ALARM_ANALOG";
        var paramElName = isDigital ? "AlarmDigitalParameters" : "AlarmAnalogParameters";
        var defaults = isDigital ? DefaultAlmdParams() : DefaultAlmaParams();
        foreach (var kv in parameters)
        {
            var matchKey = defaults.Keys.FirstOrDefault(k => k.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
            if (matchKey is null) throw new UserError($"{dt} 不支持参数「{kv.Key}」");
            defaults[matchKey] = kv.Value;
        }

        var pe = new XElement(paramElName, defaults.Select(kv => new XAttribute(kv.Key, kv.Value)));
        var tag = new XElement("Tag",
            new XAttribute("Use", "Target"),
            new XAttribute("Name", name),
            new XAttribute("TagType", "Base"),
            new XAttribute("DataType", dt),
            new XAttribute("ExternalAccess", "Read/Write"));
        if (!string.IsNullOrEmpty(description)) tag.Add(Cdata("Description", description));
        var alarmCfg = isDigital ? BuildAlarmConfig(description ?? name, "en-US", "AM") : new XElement("AlarmConfig");
        tag.Add(new XElement("Data", new XAttribute("Format", "Alarm"), pe, alarmCfg));
        return Doc("Controller", Ctx("Tags", tag));
    }

    static Dictionary<string, string> DefaultAlmdParams() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Severity"] = "500",
        ["MinDurationPRE"] = "0",
        ["ShelveDuration"] = "0",
        ["MaxShelveDuration"] = "0",
        ["ProgTime"] = "DT#1970-01-01-00:00:00.000_000Z",
        ["EnableIn"] = "false",
        ["In"] = "false",
        ["InFault"] = "false",
        ["Condition"] = "false",
        ["AckRequired"] = "true",
        ["Latched"] = "false",
        ["ProgAck"] = "false",
        ["OperAck"] = "false",
        ["ProgReset"] = "false",
        ["OperReset"] = "false",
        ["ProgSuppress"] = "false",
        ["OperSuppress"] = "false",
        ["ProgUnsuppress"] = "false",
        ["OperUnsuppress"] = "false",
        ["OperShelve"] = "false",
        ["ProgUnshelve"] = "false",
        ["OperUnshelve"] = "false",
        ["ProgDisable"] = "false",
        ["OperDisable"] = "false",
        ["ProgEnable"] = "false",
        ["OperEnable"] = "false",
        ["AlarmCountReset"] = "false",
        ["UseProgTime"] = "false",
    };

    static Dictionary<string, string> DefaultAlmaParams() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["EnableIn"] = "false",
        ["In"] = "0.0",
        ["InFault"] = "false",
        ["HHEnabled"] = "false",
        ["HEnabled"] = "false",
        ["LEnabled"] = "false",
        ["LLEnabled"] = "false",
        ["AckRequired"] = "true",
        ["ProgAckAll"] = "false",
        ["OperAckAll"] = "false",
        ["HHProgAck"] = "false",
        ["HHOperAck"] = "false",
        ["HProgAck"] = "false",
        ["HOperAck"] = "false",
        ["LProgAck"] = "false",
        ["LOperAck"] = "false",
        ["LLProgAck"] = "false",
        ["LLOperAck"] = "false",
        ["ROCPosProgAck"] = "false",
        ["ROCPosOperAck"] = "false",
        ["ROCNegProgAck"] = "false",
        ["ROCNegOperAck"] = "false",
        ["ProgSuppress"] = "false",
        ["OperSuppress"] = "false",
        ["ProgUnsuppress"] = "false",
        ["OperUnsuppress"] = "false",
        ["HHOperShelve"] = "false",
        ["HOperShelve"] = "false",
        ["LOperShelve"] = "false",
        ["LLOperShelve"] = "false",
        ["ROCPosOperShelve"] = "false",
        ["ROCNegOperShelve"] = "false",
        ["ProgUnshelveAll"] = "false",
        ["HHOperUnshelve"] = "false",
        ["HOperUnshelve"] = "false",
        ["LOperUnshelve"] = "false",
        ["LLOperUnshelve"] = "false",
        ["ROCPosOperUnshelve"] = "false",
        ["ROCNegOperUnshelve"] = "false",
        ["ProgDisable"] = "false",
        ["OperDisable"] = "false",
        ["ProgEnable"] = "false",
        ["OperEnable"] = "false",
        ["AlarmCountReset"] = "false",
        ["HHMinDurationEnable"] = "false",
        ["HMinDurationEnable"] = "false",
        ["LMinDurationEnable"] = "false",
        ["LLMinDurationEnable"] = "false",
        ["HHLimit"] = "0.0",
        ["HHSeverity"] = "500",
        ["HLimit"] = "0.0",
        ["HSeverity"] = "500",
        ["LLimit"] = "0.0",
        ["LSeverity"] = "500",
        ["LLLimit"] = "0.0",
        ["LLSeverity"] = "500",
        ["MinDurationPRE"] = "0",
        ["ShelveDuration"] = "0",
        ["MaxShelveDuration"] = "0",
        ["Deadband"] = "0.0",
        ["ROCPosLimit"] = "0.0",
        ["ROCPosSeverity"] = "500",
        ["ROCNegLimit"] = "0.0",
        ["ROCNegSeverity"] = "500",
        ["ROCPeriod"] = "0.0",
    };
}
