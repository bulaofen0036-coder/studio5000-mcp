using System.ComponentModel;
using System.Globalization;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class TrendTools
{
    private sealed record Pen(string Tag, double Min = 0, double Max = 100, bool Digital = false);
    private sealed record Trigger(string Tag, int Operation, double? TargetValue, string? TargetTag);
    private static readonly string[] Colors =
        ["00ff_0000", "0000_ff00", "0000_00ff", "00ff_00ff", "0000_ffff", "00ff_ff00", "0080_8080", "00ff_8010"];

    internal static XElement? Find(ProjectModel model, string name) =>
        Trends(model).FirstOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), name));

    private static IEnumerable<XElement> Trends(ProjectModel model) =>
        model.Doc.Root!.Elements("Controller").Elements("Trends").Elements("Trend");

    [McpServerTool(Name = "ListTrends", ReadOnly = true), Description("从工程导出中读趋势、采样、触发和 Pen 配置。")]
    public static Task<CallToolResult> ListTrends(Session s, string? name = null) => Tool.Run(s, nameof(ListTrends), async _ =>
    {
        var model = await s.ModelAsync();
        var result = Trends(model).Where(t => name is null || ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), name)).ToArray();
        if (name is not null && result.Length == 0) throw new UserError($"找不到趋势 {name}");
        return new { total = result.Length, trends = result.Select(GraphRoutineTools.ReadElement) };
    });

    [McpServerTool(Name = "CreateTrend"), Description("""
        创建趋势。pens 为 [{"tag":"Speed","min":0,"max":100},{"tag":"Run","digital":true}]，也可写 ["Speed","Run"]。
        samplePeriodMs 以毫秒计。可选 startTrigger/stopTrigger 是如 {"tag":"Speed","operation":4,"targetValue":10} 的 JSON，或用 targetTag 指向另一个 Pen。
        """)]
    public static Task<CallToolResult> CreateTrend(Session s, string name, string pens, int samplePeriodMs = 100,
        string? startTrigger = null, string? stopTrigger = null, int captureSize = 1000, string? description = null) =>
        Tool.Run(s, nameof(CreateTrend), async _ =>
        {
            Ops.RequireName(name, "趋势名");
            if (samplePeriodMs is < 1 or > 1800000) throw new UserError("samplePeriodMs 必须在 1..1800000");
            if (captureSize < 1 || captureSize > Math.Max(1000, 7200000 / samplePeriodMs))
                throw new UserError("captureSize 超出采样周期允许的采样点数");
            var items = J.Parse<System.Text.Json.JsonElement[]>(pens, "pens").Select(x => x.ValueKind == System.Text.Json.JsonValueKind.String
                ? new Pen(x.GetString()!) : J.Parse<Pen>(x.GetRawText(), "pen")).ToArray();
            if (items.Length is < 1 or > 8 || items.Any(p => string.IsNullOrWhiteSpace(p.Tag) ||
                !double.IsFinite(p.Min) || !double.IsFinite(p.Max) || p.Min >= p.Max) ||
                items.Select(p => p.Tag).Distinct(ProjectModel.Cmp).Count() != items.Length)
                throw new UserError("趋势需要 1..8 个不同的标签和有效的 Min/Max");
            var model = await s.ModelAsync();
            if (Find(model, name) is not null) throw new UserError($"趋势 {name} 已存在");
            foreach (var pen in items)
            {
                var scope = pen.Tag.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) ? null : "Controller";
                var error = CrossReference.ValidateAliasTarget(model, pen.Tag, null);
                if (error is not null) throw new UserError($"{scope ?? "Program"} Pen: {error}");
            }
            var trend = new XElement("Trend", new XAttribute("Use", "Target"), new XAttribute("Name", name),
                new XAttribute("SamplePeriod", samplePeriodMs), new XAttribute("NumberOfCaptures", 1),
                new XAttribute("CaptureSizeType", "Samples"), new XAttribute("CaptureSize", captureSize));
            AddTrigger("Start", startTrigger);
            AddTrigger("Stop", stopTrigger);
            trend.SetAttributeValue("TrendxVersion", "5.2");
            if (description is not null) trend.Add(L5xBuilder.Cdata("Description", description));
            trend.Add(new XElement("Pens", items.Select((pen, i) => new XElement("Pen",
                new XAttribute("Name", pen.Tag), new XAttribute("Color", "16#" + Colors[i]),
                new XAttribute("Visible", true), new XAttribute("Width", 1),
                new XAttribute("Type", pen.Digital ? "Digital" : "Analog"), new XAttribute("Style", 0),
                new XAttribute("Marker", 0), new XAttribute("Min", pen.Min), new XAttribute("Max", pen.Max)))));

            var builder = await Ops.Builder(s);
            var import = await Ops.ImportFragment(s, builder.Doc("Trend", L5xBuilder.Ctx("Trends", trend), name), "trend", overwrite: false);
            s.MarkChanged("trend", null, null, name);
            var readback = Find(await s.ModelAsync(), name) ?? throw new UserError($"SDK 导入后未回读到趋势 {name}");
            if ((int?)readback.Attribute("SamplePeriod") != samplePeriodMs ||
                !readback.Elements("Pens").Elements("Pen").Select(p => (string?)p.Attribute("Name"))
                    .SequenceEqual(items.Select(p => p.Tag), ProjectModel.Cmp) ||
                !ReadTrigger("Start", startTrigger) || !ReadTrigger("Stop", stopTrigger))
                throw new UserError($"SDK 回读的趋势 {name} 采样、笔或触发配置与请求不符。");
            return new { import, trend = GraphRoutineTools.ReadElement(readback) };

            void AddTrigger(string prefix, string? json)
            {
                trend.SetAttributeValue(prefix + "TriggerType", json is null ? "No Trigger" : "Event Trigger");
                if (json is null) return;
                var trigger = J.Parse<Trigger>(json, prefix + " trigger");
                var pen = items.FirstOrDefault(p => ProjectModel.Cmp.Equals(p.Tag, trigger.Tag));
                var target = items.FirstOrDefault(p => ProjectModel.Cmp.Equals(p.Tag, trigger.TargetTag));
                if (pen is null || trigger.Operation is < 0 or > 14 || (trigger.TargetTag is not null) == (trigger.TargetValue is not null) ||
                    (trigger.TargetTag is not null && target is null) ||
                    (trigger.TargetValue is { } value && !double.IsFinite(value)))
                    throw new UserError($"{prefix} trigger 需要有效的 Pen、0..14 运算及一个目标");
                trend.SetAttributeValue(prefix + "TriggerTag1", pen.Tag);
                trend.SetAttributeValue(prefix + "TriggerOperation1", trigger.Operation);
                trend.SetAttributeValue(prefix + "TriggerTargetType1", target is null ? "Target Value" : "Target Tag");
                trend.SetAttributeValue(prefix + "TriggerTargetValue1", trigger.TargetValue?.ToString("R", CultureInfo.InvariantCulture));
                trend.SetAttributeValue(prefix + "TriggerTargetTag1", target?.Tag);
            }

            bool ReadTrigger(string prefix, string? json)
            {
                if (json is null) return Normalize((string?)readback.Attribute(prefix + "TriggerType")) is "" or "NoTrigger";
                return Normalize((string?)readback.Attribute(prefix + "TriggerType")) == "EventTrigger" &&
                    new[] { "Tag1", "Operation1", "TargetType1", "TargetTag1", "TargetValue1" }.All(suffix =>
                    {
                        var key = prefix + "Trigger" + suffix;
                        var expected = (string?)trend.Attribute(key);
                        var actual = (string?)readback.Attribute(key);
                        if (expected is null) return true;
                        if (suffix == "TargetValue1")
                            return double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                                value == double.Parse(expected, CultureInfo.InvariantCulture);
                        return ProjectModel.Cmp.Equals(Normalize(actual), Normalize(expected));
                    });
            }

            static string Normalize(string? value) => value?.Replace(" ", "") ?? "";
        });
}
