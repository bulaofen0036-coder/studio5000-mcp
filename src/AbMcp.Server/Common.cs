using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Xml.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server;

public static class J
{
    public static readonly JsonSerializerOptions Opt = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    public static readonly JsonSerializerOptions In = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    public static string S(object? o) => JsonSerializer.Serialize(o, Opt);
    public static T Parse<T>(string json, string what)
    {
        try { return JsonSerializer.Deserialize<T>(json, In) ?? throw new UserError($"{what} 为空"); }
        catch (JsonException e) { throw new UserError($"{what} 不是合法 JSON：{e.Message}"); }
    }
}

/// <summary>所有工具的统一外壳：串行执行、计时、异常转成 {ok:false,...}，附带 SDK 导入日志里的定位。</summary>
public static class Tool
{
    public static CallToolResult Text(string json, bool isError) => new() { Content = [new TextContentBlock { Text = json }], IsError = isError };

    public static async Task<CallToolResult> Run(Session s, string name, Func<LogixProject?, Task<object?>> body, bool needProject = true)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await s.Run(async p =>
            {
                if (needProject && p is null) throw new UserError("没有打开的工程。先调用 OpenProject 或 CreateProject。");
                return await body(p);
            });
            return Text(J.S(new { ok = true, tool = name, ms = sw.ElapsedMilliseconds, result }), false);
        }
        catch (Exception e)
        {
            var inner = e is AggregateException a && a.InnerException is not null ? a.InnerException : e;
            var events = s.Events.Take();
            var log = ImportLog.Parse(events);
            return Text(J.S(new
            {
                ok = false,
                tool = name,
                ms = sw.ElapsedMilliseconds,
                error = inner is UserError ? inner.Message : $"{inner.GetType().Name}: {inner.Message}",
                code = SdkCode(inner.Message),
                hint = Hints.For(inner.Message),
                importLog = log.Count == 0 ? null : log,
                events = log.Count == 0 && events.Length > 0 ? events.TakeLast(30).ToArray() : null,
            }), true);
        }
    }

    /// <summary>从 SDK 报错里取错误码（如 RxCMP_E_OPERAND_TAGNOTFOUND）。</summary>
    public static string? SdkCode(string msg)
    {
        var m = System.Text.RegularExpressions.Regex.Match(msg, @"\b(Rx[A-Z]*_E_[A-Z0-9_]+|XMLSrv_E_[A-Z0-9_]+)\b");
        return m.Success ? m.Value : null;
    }
}

public static class Hints
{
    public static string? For(string msg)
    {
        if (msg.Contains("OPERAND_TAGNOTFOUND") || msg.Contains("RxSTX_E_TAG_NOT_FOUND"))
            return "引用了未定义的标签。调用 LocateBuildError 定位到梯级，或先 CheckProject 看静态诊断；补建标签用 CreateTags。";
        if (msg.Contains("AUDIT_INVALIDOPTYPE")) return "某个指令的操作数类型不对（如 TON 的第一个操作数不是 TIMER）。LocateBuildError 可定位。";
        if (msg.Contains("INSTR_NOT_ALLOWED")) return "ST 里用了不存在的函数/指令（Logix ST 没有 DINT_TO_REAL 这类转换函数，类型自动转换）。";
        if (msg.Contains("XMLSrv_E_IMPORT_ABORTED")) return "导入被整体回滚，工程没变。看 importLog 里的 Line/Column/Target 定位到片段里的具体元素。";
        if (msg.Contains("XMLSrv_E_TARGET_NOT_FOUND")) return "XPath 指向的对象不存在。先用 GetProjectOverview / ListTags 确认名字。";
        if (msg.Contains("XMLSrv_E_INCOMPATIBLE_IMPORT_TARGET")) return "片段的 TargetType 与导入接口不匹配。";
        if (msg.Contains("RxE_SYNTAX_ERROR")) return "梯级中性文本有语法错误：检查括号、分支 [ , ] 和结尾分号。";
        if (msg.Contains("hostfxr") || msg.Contains("0x800700C1")) return "环境变量 DOTNET_ROOT(x86) 必须指向 C:\\Program Files (x86)\\dotnet（32 位 .NET）。";
        if (msg.Contains("OPERAND_INVALIDDIMSPEC")) return "数组下标里嵌了数组下标（a[b[i]]）。内层下标先赋给临时 DINT。";
        if (msg.Contains("TOO_MANY_ORS")) return "一个表达式里 AND/OR 太多（8 项变量下标 BOOL 就会报）。分段落到 BOOL 临时变量。";
        if (msg.Contains("BOOLOPND_UNEXPECTED") || msg.Contains("BOPERATOR_UNEXPECTED")) return "BOOL 标签/表达式不能直接赋给整数，用 IF x THEN n := 1; ELSE n := 0; END_IF;。";
        if (msg.Contains("RxSTX_E_INVALID_FUNC")) return "ST 里用了不存在的指令（如 FLL 只能在梯形图里用）。LocateBuildError 可定位到行。";
        if (msg.Contains("EXCEEDS_MAX_COUNT")) return "超出数量上限（UDT 成员数含 BOOL 的隐藏 SINT 宿主，约 512 个）。把结构拆成子结构。";
        if (msg.Contains("INVALIDMEMSPEC")) return "访问了不存在的成员：①成员名写错，内置结构（ALARM_DIGITAL、PID、MESSAGE、TIMER 等）的成员名以 GetTag 读该标签时按成员展开的结果为准；②从外部经 AOI 实例访问它的 InOut 参数（InOut 是引用，不在实例里），改成访问调用处接的那个标签。";
        if (msg.Contains("AUDIT_MUSTBEDISCRETE")) return "COP/CPS 的源或目标写成了整个数组名；Logix 要求写首元素（如 a[0]），长度填元素个数。BOOL 数组不能 COP，改逐个赋值。";
        if (msg.Contains("INVALID_OPERANDTYPE")) return "实参类型和形参不一致（AOI 的 InOut 要求同一个数据类型名，结构相同但类型名不同也不行）。";
        if (msg.Contains("is not installed")) return "L5X 头部 SoftwareRevision 指向的 Logix Designer 版本本机没装；本机是 V37。";
        return null;
    }
}

/// <summary>工具里常用的 SDK 组合动作。都假定已在 Session.Run 锁内。</summary>
public static class Ops
{
    public static async Task<L5xBuilder> Builder(Session s)
    {
        var m = await s.ModelAsync();
        var rev = m.SoftwareRevision.Length > 0 ? m.SoftwareRevision : "37.00";
        return new L5xBuilder(m.ControllerName, rev);
    }

    /// <summary>导入一个 Controller 级片段（Use 属性决定增/改/删），返回导入日志里的警告。</summary>
    public static async Task<object> ImportFragment(Session s, System.Xml.Linq.XDocument doc, string prefix, bool overwrite = true)
    {
        var p = s.RequireProject();
        var file = s.NewWorkFile(prefix);
        L5xBuilder.Save(doc, file);
        await p.PartialImportFromXmlFileAsync("Controller", file,
            overwrite ? ImportCollisionOptions.OverwriteOnColl : ImportCollisionOptions.DiscardOnColl);
        var log = ImportLog.Parse(s.Events.Take());
        return new { fragment = file, warnings = log.Count == 0 ? null : log };
    }

    public static string RoutineXPath(string program, string routine) =>
        $"Controller/Programs/Program[@Name='{program}']/Routines/Routine[@Name='{routine}']";

    /// <summary>直接从工程导出某个例程读梯级（不走整工程快照，快）。</summary>
    public static async Task<List<RungDef>> ExportRungs(Session s, string program, string routine)
    {
        var file = s.NewWorkFile("rtn");
        await s.RequireProject().PartialExportToXmlFileAsync(RoutineXPath(program, routine), file);
        var d = System.Xml.Linq.XDocument.Load(file);
        File.Delete(file);
        return PickRoutine(d, routine).Elements("RLLContent").Elements("Rung").Select(g => new RungDef(
            int.TryParse((string?)g.Attribute("Number"), out var n) ? n : -1, (string?)g.Attribute("Type") ?? "N",
            g.Element("Text")?.Value.Trim() ?? "", g.Element("Comment")?.Value.Trim())).ToList();
    }

    /// <summary>从例程局部导出里取目标例程。导出会带 Use="Reference" 的被调例程（没有 Type），不能取第一个。</summary>
    public static System.Xml.Linq.XElement PickRoutine(System.Xml.Linq.XDocument d, string routine)
    {
        var candidates = d.Descendants("Routine").Where(r => (string?)r.Attribute("Use") != "Reference" && r.Attribute("Type") is not null
            && string.Equals((string?)r.Attribute("Name"), routine, StringComparison.OrdinalIgnoreCase)).ToList();
        return candidates.FirstOrDefault(r => (string?)r.Attribute("Use") == "Target") ?? candidates.FirstOrDefault()
            ?? throw new UserError($"导出里没有例程 {routine}");
    }

    public static void RequireName(string name, string what)
    {
        if (string.IsNullOrWhiteSpace(name) || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]{0,39}$") || name.Contains("__") || name.EndsWith('_'))
            throw new UserError($"{what}「{name}」不是合法 Logix 标识符：字母或下划线开头，只含字母数字下划线，≤40 字符，不能连续两个下划线，不能以下划线结尾。");
    }
}
