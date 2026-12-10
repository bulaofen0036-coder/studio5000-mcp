using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class ControllerTools
{
    static readonly HashSet<string> ValidSfcExecution = new(StringComparer.OrdinalIgnoreCase) { "CurrentActive", "UntilFalse" };
    static readonly HashSet<string> ValidSfcRestart = new(StringComparer.OrdinalIgnoreCase) { "MostRecent", "InitialStep" };
    static readonly HashSet<string> ValidSfcLastScan = new(StringComparer.OrdinalIgnoreCase) { "DontScan", "ProgrammaticReset", "AutomaticReset" };

    [McpServerTool(Name = "GetControllerProperties", ReadOnly = true), Description("读取控制器全局属性：名称、型号、版本、项目说明、故障处理程序（MajorFaultProgram）、上电处理程序（PowerLossProgram）、SFC 执行控制、TimeSlice、WallClockTime/时区、MatchProjectToController 等。")]
    public static Task<CallToolResult> GetControllerProperties(Session s) => Tool.Run(s, nameof(GetControllerProperties), async _ =>
    {
        var m = await s.ModelAsync();
        var c = m.Doc.Root!.Element("Controller")!;
        var wc = c.Element("WallClockTime");
        var ts = c.Element("TimeSynchronize");
        static string? ReadDesc(XElement? descEl, string? curLang, string? defLang)
        {
            if (descEl is null) return null;
            var locs = descEl.Elements("LocalizedDescription").ToList();
            if (locs.Count == 0) return descEl.Value.Trim();
            var pick = locs.FirstOrDefault(x => string.Equals((string?)x.Attribute("Lang"), curLang, StringComparison.OrdinalIgnoreCase))
                ?? locs.FirstOrDefault(x => string.Equals((string?)x.Attribute("Lang"), defLang, StringComparison.OrdinalIgnoreCase))
                ?? locs[0];
            return pick.Value.Trim();
        }
        var curL = (string?)c.Attribute("CurrentProjectLanguage");
        var defL = (string?)c.Attribute("DefaultProjectLanguage");
        return new
        {
            name = (string?)c.Attribute("Name"),
            processorType = (string?)c.Attribute("ProcessorType"),
            majorRev = (string?)c.Attribute("MajorRev"),
            minorRev = (string?)c.Attribute("MinorRev"),
            softwareRevision = m.SoftwareRevision,
            description = ReadDesc(c.Element("Description"), curL, defL),
            majorFaultProgram = (string?)c.Attribute("MajorFaultProgram"),
            powerLossProgram = (string?)c.Attribute("PowerLossProgram"),
            sfcExecutionControl = (string?)c.Attribute("SFCExecutionControl"),
            sfcRestartPosition = (string?)c.Attribute("SFCRestartPosition"),
            sfcLastScan = (string?)c.Attribute("SFCLastScan"),
            timeSlice = (string?)c.Attribute("TimeSlice"),
            shareUnusedTimeSlice = (string?)c.Attribute("ShareUnusedTimeSlice"),
            matchProjectToController = (string?)c.Attribute("MatchProjectToController"),
            inhibitAutomaticFirmwareUpdate = (string?)c.Attribute("InhibitAutomaticFirmwareUpdate"),
            reportMinorOverflow = (string?)c.Attribute("ReportMinorOverflow"),
            webServerEnabled = (string?)c.Attribute("WebServerEnabled"),
            currentProjectLanguage = (string?)c.Attribute("CurrentProjectLanguage"),
            defaultProjectLanguage = (string?)c.Attribute("DefaultProjectLanguage"),
            wallClockTime = wc is null ? null : new
            {
                localTimeAdjustment = (string?)wc.Attribute("LocalTimeAdjustment"),
                timeZone = (string?)wc.Attribute("TimeZone"),
            },
            timeSynchronize = ts is null ? null : new
            {
                ptpEnable = (string?)ts.Attribute("PTPEnable"),
                priority1 = (string?)ts.Attribute("Priority1"),
                priority2 = (string?)ts.Attribute("Priority2"),
            },
        };
    });

    [McpServerTool(Name = "SetControllerProperties"), Description("""
        修改控制器全局属性（走整工程 L5X 往返 + ReloadFromL5xAsync；操作前自动备份原 ACD，失败自动回滚恢复）。
        支持：description（空串=清除）、majorFaultProgram（空串=清除）、powerLossProgram（空串=清除）、
        sfcExecutionControl（CurrentActive/UntilFalse）、sfcRestartPosition（MostRecent/InitialStep）、sfcLastScan（DontScan/ProgrammaticReset/AutomaticReset）、
        timeSlice（10..90，仅支持 TimeSlice 的系列）、timeZone（分钟偏移，如 480=+08:00）、localTimeAdjustment、ptpEnable、matchProjectToController、reportMinorOverflow。
        """)]
    public static Task<CallToolResult> SetControllerProperties(Session s,
        [Description("项目说明；空串=清除")] string? description = null,
        [Description("主故障处理程序名（必须存在且未排入任务）；空串=清除")] string? majorFaultProgram = null,
        [Description("上电处理程序名（必须存在且未排入任务）；空串=清除")] string? powerLossProgram = null,
        [Description("CurrentActive / UntilFalse")] string? sfcExecutionControl = null,
        [Description("MostRecent / InitialStep")] string? sfcRestartPosition = null,
        [Description("DontScan / ProgrammaticReset / AutomaticReset")] string? sfcLastScan = null,
        [Description("系统开销时间片 10..90")] int? timeSlice = null,
        [Description("WallClockTime 时区索引（0..120，0=默认/UTC）")] int? timeZone = null,
        [Description("WallClockTime 本地时间微调（秒）")] int? localTimeAdjustment = null,
        [Description("启用 IEEE 1588 PTP 时间同步")] bool? ptpEnable = null,
        [Description("MatchProjectToController")] bool? matchProjectToController = null,
        [Description("ReportMinorOverflow")] bool? reportMinorOverflow = null,
        [Description("当前项目文档语言（如 en-US / zh-CN），启用多语言文档")] string? currentProjectLanguage = null,
        [Description("默认项目文档语言（如 en-US）")] string? defaultProjectLanguage = null) => Tool.Run(s, nameof(SetControllerProperties), async _ =>
    {
        var m = await s.ModelAsync();
        var scheduled = m.Tasks.SelectMany(t => t.ScheduledPrograms).ToHashSet(ProjectModel.Cmp);

        void ValidateSpecialProgram(string? progName, string label)
        {
            if (string.IsNullOrEmpty(progName)) return;
            var prog = m.FindProgram(progName) ?? throw new UserError($"{label}「{progName}」不存在");
            if (scheduled.Contains(prog.Name)) throw new UserError($"{label}「{prog.Name}」已排入任务，不能同时作为控制器故障/上电处理程序（先 ScheduleProgram unschedule=true）");
        }
        ValidateSpecialProgram(majorFaultProgram, "majorFaultProgram");
        ValidateSpecialProgram(powerLossProgram, "powerLossProgram");

        if (sfcExecutionControl is not null && !ValidSfcExecution.Contains(sfcExecutionControl.Trim()))
            throw new UserError($"非法 sfcExecutionControl「{sfcExecutionControl}」，允许：CurrentActive / UntilFalse");
        if (sfcRestartPosition is not null && !ValidSfcRestart.Contains(sfcRestartPosition.Trim()))
            throw new UserError($"非法 sfcRestartPosition「{sfcRestartPosition}」，允许：MostRecent / InitialStep");
        if (sfcLastScan is not null && !ValidSfcLastScan.Contains(sfcLastScan.Trim()))
            throw new UserError($"非法 sfcLastScan「{sfcLastScan}」，允许：DontScan / ProgrammaticReset / AutomaticReset");
        if (timeSlice is < 10 or > 90) throw new UserError($"timeSlice={timeSlice} 越界（允许 10..90）");
        if (timeZone is < 0 or > 120) throw new UserError($"timeZone={timeZone} 越界（允许 0..120 时区索引）");

        var fullL5x = await s.ExportFullAsync();
        var doc = XDocument.Load(fullL5x, LoadOptions.PreserveWhitespace);
        var c = doc.Root!.Element("Controller")!;

        if (majorFaultProgram is not null)
            c.SetAttributeValue("MajorFaultProgram", majorFaultProgram.Length == 0 ? null : m.FindProgram(majorFaultProgram)!.Name);
        if (powerLossProgram is not null)
            c.SetAttributeValue("PowerLossProgram", powerLossProgram.Length == 0 ? null : m.FindProgram(powerLossProgram)!.Name);
        if (sfcExecutionControl is not null)
            c.SetAttributeValue("SFCExecutionControl", ValidSfcExecution.First(x => x.Equals(sfcExecutionControl.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (sfcRestartPosition is not null)
            c.SetAttributeValue("SFCRestartPosition", ValidSfcRestart.First(x => x.Equals(sfcRestartPosition.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (sfcLastScan is not null)
            c.SetAttributeValue("SFCLastScan", ValidSfcLastScan.First(x => x.Equals(sfcLastScan.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (timeSlice is not null) c.SetAttributeValue("TimeSlice", timeSlice.Value);
        if (matchProjectToController is not null) c.SetAttributeValue("MatchProjectToController", matchProjectToController.Value ? "true" : "false");
        if (reportMinorOverflow is not null) c.SetAttributeValue("ReportMinorOverflow", reportMinorOverflow.Value ? "true" : "false");
        if (!string.IsNullOrWhiteSpace(currentProjectLanguage)) c.SetAttributeValue("CurrentProjectLanguage", currentProjectLanguage.Trim());
        if (!string.IsNullOrWhiteSpace(defaultProjectLanguage)) c.SetAttributeValue("DefaultProjectLanguage", defaultProjectLanguage.Trim());

        var activeLang = (string?)c.Attribute("DefaultProjectLanguage") ?? (string?)c.Attribute("CurrentProjectLanguage");
        if (description is not null)
        {
            c.Elements("Description").Remove();
            if (description.Length > 0)
            {
                if (!string.IsNullOrWhiteSpace(activeLang))
                    c.AddFirst(new XElement("Description", new XElement("LocalizedDescription", new XAttribute("Lang", activeLang), new XCData(description))));
                else
                    c.AddFirst(L5xBuilder.Cdata("Description", description));
            }
        }
        // 转换文档文本，保留图页名及其他结构字段。
        if (!string.IsNullOrWhiteSpace(activeLang))
            LocalizationTools.LocalizeProjectDocuments(c, activeLang);

        if (timeZone is not null || localTimeAdjustment is not null)
        {
            var wc = c.Element("WallClockTime");
            if (wc is null) { wc = new XElement("WallClockTime", new XAttribute("LocalTimeAdjustment", 0), new XAttribute("TimeZone", 0)); c.Add(wc); }
            if (timeZone is not null) wc.SetAttributeValue("TimeZone", timeZone.Value);
            if (localTimeAdjustment is not null) wc.SetAttributeValue("LocalTimeAdjustment", localTimeAdjustment.Value);
        }

        if (ptpEnable is not null)
        {
            var ts = c.Element("TimeSynchronize");
            if (ts is null) { ts = new XElement("TimeSynchronize", new XAttribute("Priority1", 128), new XAttribute("Priority2", 128), new XAttribute("PTPEnable", "false")); c.Add(ts); }
            ts.SetAttributeValue("PTPEnable", ptpEnable.Value ? "true" : "false");
        }

        L5xBuilder.Save(doc, fullL5x);
        await s.ReloadFromL5xAsync(fullL5x);
        s.MarkChanged("controllerProperties", null, null, "update");

        var m2 = await s.ModelAsync();
        var c2 = m2.Doc.Root!.Element("Controller")!;
        var curL2 = (string?)c2.Attribute("CurrentProjectLanguage");
        var defL2 = (string?)c2.Attribute("DefaultProjectLanguage");
        var desc2 = c2.Element("Description") is { } de2
            ? (de2.Elements("LocalizedDescription").FirstOrDefault(x => string.Equals((string?)x.Attribute("Lang"), curL2 ?? defL2, StringComparison.OrdinalIgnoreCase))?.Value.Trim()
               ?? de2.Elements("LocalizedDescription").FirstOrDefault()?.Value.Trim()
               ?? de2.Value.Trim())
            : null;
        return new
        {
            updated = true,
            description = desc2,
            majorFaultProgram = (string?)c2.Attribute("MajorFaultProgram"),
            powerLossProgram = (string?)c2.Attribute("PowerLossProgram"),
            sfcExecutionControl = (string?)c2.Attribute("SFCExecutionControl"),
            sfcRestartPosition = (string?)c2.Attribute("SFCRestartPosition"),
            sfcLastScan = (string?)c2.Attribute("SFCLastScan"),
            timeSlice = (string?)c2.Attribute("TimeSlice"),
            currentProjectLanguage = (string?)c2.Attribute("CurrentProjectLanguage"),
            defaultProjectLanguage = (string?)c2.Attribute("DefaultProjectLanguage"),
            wallClockTime = new
            {
                localTimeAdjustment = (string?)c2.Element("WallClockTime")?.Attribute("LocalTimeAdjustment"),
                timeZone = (string?)c2.Element("WallClockTime")?.Attribute("TimeZone"),
            },
            ptpEnable = (string?)c2.Element("TimeSynchronize")?.Attribute("PTPEnable"),
        };
    });
}
