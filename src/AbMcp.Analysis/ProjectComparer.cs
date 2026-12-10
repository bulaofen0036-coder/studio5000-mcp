using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record ProjectDiff(string Category, string Kind, string Target, object? Left = null, object? Right = null);

public sealed record ProjectCompareResult(
    bool Same,
    int TotalDiffs,
    bool Truncated,
    IReadOnlyDictionary<string, int> Summary,
    IReadOnlyList<ProjectDiff> Diffs);

/// <summary>
/// 结构化离线对比两份 L5X 工程模型。
/// 覆盖：控制器、任务、UDT（含成员与描述）、AOI（参数/本地标签/默认值/内部 RLL·ST·FBD·SFC 例程）、
/// 模块、标签（含初值/成员注释）、程序与例程（RLL/ST/FBD/SFC）、单/多语言文档与梯级注释。
/// 元信息（创建人/修改时间/DataExchangeId 等）默认忽略，可通过 includeMetadata=true 开启。
/// </summary>
public static class ProjectComparer
{
    static readonly string[] ControllerAttrs =
    [
        "Name", "ProcessorType", "MajorRev", "MinorRev", "MajorFaultProgram",
        "PowerLossProgram", "SFCExecutionControl", "SFCRestartPosition", "SFCLastScan", "TimeSlice",
        "ProjectLanguage", "CurrentProjectLanguage", "DefaultProjectLanguage"
    ];

    static readonly string[] ControllerMetadataAttrs =
    [
        "ProjectCreationDate", "LastModifiedDate", "DataExchangeId"
    ];

    static readonly string[] AoiMetadataAttrs =
    [
        "CreatedDate", "CreatedBy", "EditedDate", "EditedBy", "SoftwareRevision"
    ];

    static readonly string[] AoiBehaviorAttrs =
    [
        "Revision", "RevisionExtension", "Vendor",
        "ExecutePrescan", "ExecutePostscan", "ExecuteEnableInFalse"
    ];

    public static ProjectCompareResult Compare(ProjectModel left, ProjectModel right, int limit = 200, bool includeMetadata = false)
    {
        if (limit <= 0) limit = 200;
        var diffs = new List<ProjectDiff>();
        void Add(string category, string kind, string target, object? leftVal = null, object? rightVal = null) =>
            diffs.Add(new ProjectDiff(category, kind, target, leftVal, rightVal));

        var lRoot = left.Doc.Root!;
        var rRoot = right.Doc.Root!;
        var lc = lRoot.Element("Controller")!;
        var rc = rRoot.Element("Controller")!;

        // 0) 可选元信息
        if (includeMetadata)
        {
            CompareAttr(lRoot, rRoot, "ExportDate", "metadata", "Root/Metadata/ExportDate", Add);
            foreach (var a in ControllerMetadataAttrs)
                CompareAttr(lc, rc, a, "metadata", $"Controller/Metadata/{a}", Add);
        }

        // 1) Controller 属性与文档
        foreach (var a in ControllerAttrs)
            CompareAttr(lc, rc, a, "controller", a, Add);
        CompareDocElement(lc.Element("Description"), rc.Element("Description"), "LocalizedDescription", "doc", "Controller/Description", Add);

        // 2) Tasks
        DiffMap("task", left.Tasks, right.Tasks, x => x.Name, (l, r) =>
        {
            var ls = $"{l.Type}|rate={l.Rate}|pri={l.Priority}|wd={l.Watchdog}|inh={l.InhibitTask}|duo={l.DisableUpdateOutputs}|ev={l.EventTrigger}:{l.EventTag}:{l.EnableTimeout}|progs={string.Join(",", l.ScheduledPrograms)}";
            var rs = $"{r.Type}|rate={r.Rate}|pri={r.Priority}|wd={r.Watchdog}|inh={r.InhibitTask}|duo={r.DisableUpdateOutputs}|ev={r.EventTrigger}:{r.EventTag}:{r.EnableTimeout}|progs={string.Join(",", r.ScheduledPrograms)}";
            if (ls != rs) Add("task", "modified", l.Name, ls, rs);
            var lEl = FindNamed(lc.Element("Tasks"), "Task", l.Name);
            var rEl = FindNamed(rc.Element("Tasks"), "Task", r.Name);
            CompareDocElement(lEl?.Element("Description"), rEl?.Element("Description"), "LocalizedDescription", "doc", $"Task:{l.Name}/Description", Add);
        }, Add);

        // 3) DataTypes（含成员与描述）
        DiffMap("datatype", left.DataTypes, right.DataTypes, x => x.Name, (l, r) =>
        {
            var lm = string.Join(";", l.Members.Where(x => !x.Hidden).Select(x => $"{x.Name}:{x.DataType}[{x.Dimension}]:{x.BitTarget}:{x.BitNumber}:{x.ExternalAccess}"));
            var rm = string.Join(";", r.Members.Where(x => !x.Hidden).Select(x => $"{x.Name}:{x.DataType}[{x.Dimension}]:{x.BitTarget}:{x.BitNumber}:{x.ExternalAccess}"));
            if (l.Family != r.Family || lm != rm) Add("datatype", "modified", l.Name, $"{l.Family}|{lm}", $"{r.Family}|{rm}");

            var lEl = FindNamed(lc.Element("DataTypes"), "DataType", l.Name);
            var rEl = FindNamed(rc.Element("DataTypes"), "DataType", r.Name);
            CompareDocElement(lEl?.Element("Description"), rEl?.Element("Description"), "LocalizedDescription", "doc", $"DataType:{l.Name}/Description", Add);
            CompareMemberDocs(l.Name, lEl, rEl, Add);
        }, Add);

        // 4) AOIs（完整内部：属性、元信息、文档、参数、本地标签、默认值、内部例程）
        DiffMap("aoi", left.Aois, right.Aois, x => x.Name, (l, r) =>
        {
            var lEl = FindAoiElement(lc, l.Name);
            var rEl = FindAoiElement(rc, r.Name);
            CompareAoiDetails(l, r, lEl, rEl, includeMetadata, Add);
        }, Add);

        // 5) Modules
        DiffMap("module", left.Modules, right.Modules, x => x.Name, (l, r) =>
        {
            var lm = $"{l.CatalogNumber}|parent={l.ParentModule}:{l.ParentPortId}|addr={l.Address}|inh={l.Inhibited}";
            var rm = $"{r.CatalogNumber}|parent={r.ParentModule}:{r.ParentPortId}|addr={r.Address}|inh={r.Inhibited}";
            if (lm != rm) Add("module", "modified", l.Name, lm, rm);
            CompareDocElement(l.Element.Element("Description"), r.Element.Element("Description"), "LocalizedDescription", "doc", $"Module:{l.Name}/Description", Add);
        }, Add);

        // 6) Controller Tags
        CompareTagList("Controller", lc.Element("Tags"), rc.Element("Tags"), left.ControllerTags, right.ControllerTags, Add);

        // 7) Programs + Program Tags + Routines (RLL/ST/FBD/SFC)
        DiffMap("program", left.Programs, right.Programs, x => x.Name, (lp, rp) =>
        {
            var lEl = FindNamed(lc.Element("Programs"), "Program", lp.Name);
            var rEl = FindNamed(rc.Element("Programs"), "Program", rp.Name);
            var lmeta = $"main={lp.MainRoutine}|fault={lp.FaultRoutine}|dis={lp.Disabled}|par={lp.Parent}|fld={lp.UseAsFolder}";
            var rmeta = $"main={rp.MainRoutine}|fault={rp.FaultRoutine}|dis={rp.Disabled}|par={rp.Parent}|fld={rp.UseAsFolder}";
            if (lmeta != rmeta) Add("program", "modified", lp.Name, lmeta, rmeta);
            CompareDocElement(lEl?.Element("Description"), rEl?.Element("Description"), "LocalizedDescription", "doc", $"Program:{lp.Name}/Description", Add);

            CompareTagList("Program:" + lp.Name, lEl?.Element("Tags"), rEl?.Element("Tags"), lp.Tags, rp.Tags, Add);
            CompareRoutineList(lp.Name, lEl?.Element("Routines"), rEl?.Element("Routines"), lp.Routines, rp.Routines, Add);
        }, Add);

        var byCat = diffs.GroupBy(d => d.Category).ToDictionary(g => g.Key, g => g.Count());
        return new ProjectCompareResult(
            Same: diffs.Count == 0,
            TotalDiffs: diffs.Count,
            Truncated: diffs.Count > limit,
            Summary: byCat,
            Diffs: diffs.Take(limit).ToList());
    }

    static void CompareAoiDetails(AoiDef l, AoiDef r, XElement? lEl, XElement? rEl, bool includeMetadata,
        Action<string, string, string, object?, object?> add)
    {
        var prefix = $"AOI:{l.Name}";
        if (l.Protected != r.Protected)
            add("aoi", "modified", $"{prefix}/Protected", l.Protected, r.Protected);

        if (lEl is not null && rEl is not null)
        {
            foreach (var a in AoiBehaviorAttrs)
                CompareAttr(lEl, rEl, a, "aoi", $"{prefix}/{a}", add);
            CompareDocElement(lEl.Element("RevisionNote"), rEl.Element("RevisionNote"), "LocalizedRevisionNote", "doc", $"{prefix}/RevisionNote", add);
            CompareDocElement(lEl.Element("Description"), rEl.Element("Description"), "LocalizedDescription", "doc", $"{prefix}/Description", add);
            if (includeMetadata)
                foreach (var a in AoiMetadataAttrs)
                    CompareAttr(lEl, rEl, a, "metadata", $"{prefix}/Metadata/{a}", add);
        }

        // Parameters
        var lParams = lEl?.Element("Parameters")?.Elements("Parameter").ToList() ?? [];
        var rParams = rEl?.Element("Parameters")?.Elements("Parameter").ToList() ?? [];
        DiffMap("aoiParameter", lParams, rParams, e => (string?)e.Attribute("Name") ?? "", (lp, rp) =>
        {
            var pname = (string?)lp.Attribute("Name") ?? "";
            var path = $"{prefix}/Parameter/{pname}";
            var lSig = AoiParamSig(lp);
            var rSig = AoiParamSig(rp);
            if (lSig != rSig) add("aoiParameter", "modified", path, lSig, rSig);
            var lDef = CanonicalData(lp.Elements("DefaultData"));
            var rDef = CanonicalData(rp.Elements("DefaultData"));
            if (lDef != rDef) add("aoiParameter", "modified", $"{path}/DefaultData", lDef, rDef);
            CompareDocElement(lp.Element("Description"), rp.Element("Description"), "LocalizedDescription", "doc", $"{path}/Description", add);
        }, add, $"{prefix}/Parameter/");

        // LocalTags
        var lLocals = lEl?.Element("LocalTags")?.Elements("LocalTag").ToList() ?? [];
        var rLocals = rEl?.Element("LocalTags")?.Elements("LocalTag").ToList() ?? [];
        DiffMap("aoiLocalTag", lLocals, rLocals, e => (string?)e.Attribute("Name") ?? "", (ll, rl) =>
        {
            var lname = (string?)ll.Attribute("Name") ?? "";
            var path = $"{prefix}/LocalTag/{lname}";
            var lSig = AoiLocalSig(ll);
            var rSig = AoiLocalSig(rl);
            if (lSig != rSig) add("aoiLocalTag", "modified", path, lSig, rSig);
            var lDef = CanonicalData(ll.Elements("DefaultData"));
            var rDef = CanonicalData(rl.Elements("DefaultData"));
            if (lDef != rDef) add("aoiLocalTag", "modified", $"{path}/DefaultData", lDef, rDef);
            CompareDocElement(ll.Element("Description"), rl.Element("Description"), "LocalizedDescription", "doc", $"{path}/Description", add);
        }, add, $"{prefix}/LocalTag/");

        // AOI 内部例程
        CompareRoutineList($"{prefix}/Routine", lEl?.Element("Routines"), rEl?.Element("Routines"), l.Routines, r.Routines, add);
    }

    static string AoiParamSig(XElement p) =>
        $"type={(string?)p.Attribute("TagType") ?? "Base"}|dt={(string?)p.Attribute("DataType")}|dim={(string?)p.Attribute("Dimensions")}|usage={(string?)p.Attribute("Usage")}|radix={(string?)p.Attribute("Radix")}|req={(string?)p.Attribute("Required")}|vis={(string?)p.Attribute("Visible")}|const={(string?)p.Attribute("Constant")}|ea={(string?)p.Attribute("ExternalAccess")}|alias={(string?)p.Attribute("AliasFor")}";

    static string AoiLocalSig(XElement t) =>
        $"dt={(string?)t.Attribute("DataType")}|dim={(string?)t.Attribute("Dimensions")}|radix={(string?)t.Attribute("Radix")}|ea={(string?)t.Attribute("ExternalAccess")}";

    static void CompareRoutineList(string containerPrefix, XElement? lRoutinesEl, XElement? rRoutinesEl,
        IReadOnlyList<RoutineDef> leftRoutines, IReadOnlyList<RoutineDef> rightRoutines,
        Action<string, string, string, object?, object?> add)
    {
        DiffMap("routine", leftRoutines, rightRoutines, x => x.Name, (lr, rr) =>
        {
            var rPath = $"{containerPrefix}/{lr.Name}";
            var lEl = FindNamed(lRoutinesEl, "Routine", lr.Name);
            var rEl = FindNamed(rRoutinesEl, "Routine", rr.Name);
            CompareDocElement(lEl?.Element("Description"), rEl?.Element("Description"), "LocalizedDescription", "doc", $"{rPath}/Description", add);

            if (lr.Protected != rr.Protected)
                add("routine", "modified", $"{rPath}/Protected", lr.Protected, rr.Protected);
            if (!lr.Type.Equals(rr.Type, StringComparison.OrdinalIgnoreCase))
            {
                add("routine", "modified", rPath, lr.Type, rr.Type);
                return;
            }

            if (lr.Type.Equals("RLL", StringComparison.OrdinalIgnoreCase))
            {
                CompareRllRoutine(rPath, lr, rr, lEl, rEl, add);
            }
            else if (lr.Type.Equals("ST", StringComparison.OrdinalIgnoreCase))
            {
                int max = Math.Max(lr.Lines.Count, rr.Lines.Count);
                for (int i = 0; i < max; i++)
                {
                    var ll = i < lr.Lines.Count ? lr.Lines[i].Text : null;
                    var rl = i < rr.Lines.Count ? rr.Lines[i].Text : null;
                    if (ll is null) add("stLine", "added", $"{rPath}:{i}", null, rl);
                    else if (rl is null) add("stLine", "removed", $"{rPath}:{i}", ll, null);
                    else if (ll != rl) add("stLine", "modified", $"{rPath}:{i}", ll, rl);
                }
            }
            else if (lr.Type.Equals("FBD", StringComparison.OrdinalIgnoreCase))
            {
                CompareFbdContent(rPath, lr.Graph ?? lEl?.Element("FBDContent"), rr.Graph ?? rEl?.Element("FBDContent"), add);
            }
            else if (lr.Type.Equals("SFC", StringComparison.OrdinalIgnoreCase))
            {
                CompareSfcContent(rPath, lr.Graph ?? lEl?.Element("SFCContent"), rr.Graph ?? rEl?.Element("SFCContent"), add);
            }
        }, add, containerPrefix + "/");
    }

    static void CompareRllRoutine(string rPath, RoutineDef lr, RoutineDef rr, XElement? lEl, XElement? rEl,
        Action<string, string, string, object?, object?> add)
    {
        var lRungEls = lEl?.Element("RLLContent")?.Elements("Rung").ToList() ?? [];
        var rRungEls = rEl?.Element("RLLContent")?.Elements("Rung").ToList() ?? [];
        int max = Math.Max(lr.Rungs.Count, rr.Rungs.Count);
        for (int i = 0; i < max; i++)
        {
            var lg = i < lr.Rungs.Count ? lr.Rungs[i] : null;
            var rg = i < rr.Rungs.Count ? rr.Rungs[i] : null;
            var lCmtEl = i < lRungEls.Count ? lRungEls[i].Element("Comment") : null;
            var rCmtEl = i < rRungEls.Count ? rRungEls[i].Element("Comment") : null;
            if (lg is null)
            {
                add("rung", "added", $"{rPath}[{i}]", null, rg!.Text);
                var rCmt = ReadDocMap(rCmtEl, "LocalizedComment");
                if (rCmt is not null) add("doc", "added", $"{rPath}[{i}]/Comment", null, rCmt);
            }
            else if (rg is null)
            {
                add("rung", "removed", $"{rPath}[{i}]", lg.Text, null);
                var lCmt = ReadDocMap(lCmtEl, "LocalizedComment");
                if (lCmt is not null) add("doc", "removed", $"{rPath}[{i}]/Comment", lCmt, null);
            }
            else
            {
                if (lg.Text != rg.Text || lg.Type != rg.Type)
                    add("rung", "modified", $"{rPath}[{i}]", new { type = lg.Type, text = lg.Text }, new { type = rg.Type, text = rg.Text });
                CompareDocElement(lCmtEl, rCmtEl, "LocalizedComment", "doc", $"{rPath}[{i}]/Comment", add);
            }
        }
    }

    // ---------------- FBD 图形对比 ----------------
    static void CompareFbdContent(string rPath, XElement? leftFbd, XElement? rightFbd,
        Action<string, string, string, object?, object?> add)
    {
        if (leftFbd is null && rightFbd is null) return;
        if (leftFbd is null) { add("fbd", "added", $"{rPath}/FBDContent", null, "present"); return; }
        if (rightFbd is null) { add("fbd", "removed", $"{rPath}/FBDContent", "present", null); return; }

        var lSheets = leftFbd.Elements("Sheet").ToList();
        var rSheets = rightFbd.Elements("Sheet").ToList();
        DiffMap("fbdSheet", lSheets, rSheets, s => (string?)s.Attribute("Number") ?? "", (ls, rs) =>
        {
            var num = (string?)ls.Attribute("Number") ?? "?";
            var sPath = $"{rPath}/Sheet[{num}]";
            CompareDocElement(ls.Element("Description"), rs.Element("Description"), "LocalizedDescription", "doc", $"{sPath}/Description", add);

            // 1) 非 Wire 的块/元素（IRef, ORef, ICon, OCon, Block, AddOnInstruction, Function, TextBox 等）
            var lNodes = ls.Elements().Where(e => e.Name.LocalName is not ("Wire" or "Description" or "FeedbackWire")).ToList();
            var rNodes = rs.Elements().Where(e => e.Name.LocalName is not ("Wire" or "Description" or "FeedbackWire")).ToList();
            DiffMap("fbdElement", lNodes, rNodes, e => $"{e.Name.LocalName}[{(string?)e.Attribute("ID") ?? "?"}]", (ln, rn) =>
            {
                var key = $"{ln.Name.LocalName}[{(string?)ln.Attribute("ID") ?? "?"}]";
                var lSig = CanonicalXml(ln);
                var rSig = CanonicalXml(rn);
                if (lSig != rSig)
                    add("fbdElement", "modified", $"{sPath}/{key}", SummarizeFbdNode(ln), SummarizeFbdNode(rn));
            }, add, sPath + "/");

            // 2) Wire & FeedbackWire（按规范化连线端点对比）
            CompareFbdWires(sPath, "Wire", ls.Elements("Wire"), rs.Elements("Wire"), add);
            CompareFbdWires(sPath, "FeedbackWire", ls.Elements("FeedbackWire"), rs.Elements("FeedbackWire"), add);
        }, add, $"{rPath}/Sheet/");
    }

    static void CompareFbdWires(string sPath, string wireTag, IEnumerable<XElement> lw, IEnumerable<XElement> rw,
        Action<string, string, string, object?, object?> add)
    {
        static string WireKey(XElement w)
        {
            var fid = (string?)w.Attribute("FromID") ?? "?";
            var fp = (string?)w.Attribute("FromParam");
            var tid = (string?)w.Attribute("ToID") ?? "?";
            var tp = (string?)w.Attribute("ToParam");
            var from = string.IsNullOrEmpty(fp) ? fid : $"{fid}.{fp}";
            var to = string.IsNullOrEmpty(tp) ? tid : $"{tid}.{tp}";
            return $"{from}->{to}";
        }
        var lSet = lw.Select(WireKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rSet = rw.Select(WireKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var k in lSet.Where(k => !rSet.Contains(k)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            add("fbdWire", "removed", $"{sPath}/{wireTag}[{k}]", k, null);
        foreach (var k in rSet.Where(k => !lSet.Contains(k)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            add("fbdWire", "added", $"{sPath}/{wireTag}[{k}]", null, k);
    }

    static string SummarizeFbdNode(XElement e)
    {
        var attrs = e.Attributes().OrderBy(a => a.Name.LocalName, StringComparer.Ordinal)
            .Select(a => $"{a.Name.LocalName}={a.Value}");
        var inner = e.Elements().Select(c => $"{c.Name.LocalName}({string.Join(",", c.Attributes().Select(a => $"{a.Name.LocalName}={a.Value}"))}{(!c.HasElements && !string.IsNullOrWhiteSpace(c.Value) ? ":" + c.Value.Trim() : "")})");
        var text = !e.HasElements && !string.IsNullOrWhiteSpace(e.Value) ? $"|{e.Value.Trim()}" : "";
        return $"{e.Name.LocalName}({string.Join(", ", attrs)}){(inner.Any() ? " [" + string.Join("; ", inner) + "]" : "")}{text}";
    }

    // ---------------- SFC 图形对比 ----------------
    static void CompareSfcContent(string rPath, XElement? leftSfc, XElement? rightSfc,
        Action<string, string, string, object?, object?> add)
    {
        if (leftSfc is null && rightSfc is null) return;
        if (leftSfc is null) { add("sfc", "added", $"{rPath}/SFCContent", null, "present"); return; }
        if (rightSfc is null) { add("sfc", "removed", $"{rPath}/SFCContent", "present", null); return; }

        // 1) Steps（含 Actions 及 Action Body ST）
        DiffMap("sfcStep", leftSfc.Elements("Step"), rightSfc.Elements("Step"),
            e => $"{(string?)e.Attribute("ID") ?? "?"}:{(string?)e.Attribute("Name") ?? ""}", (ls, rs) =>
            {
                var id = (string?)ls.Attribute("ID") ?? "?";
                var name = (string?)ls.Attribute("Name") ?? "";
                var sPath = $"{rPath}/Step[{id}:{name}]";
                var lAttr = CanonicalAttrs(ls);
                var rAttr = CanonicalAttrs(rs);
                if (lAttr != rAttr) add("sfcStep", "modified", sPath, lAttr, rAttr);

                // Step 内预设/限时表达式
                foreach (var sec in new[] { "Preset", "LimitHigh", "LimitLow" })
                    CompareSfcStSection($"{sPath}/{sec}", ls.Element(sec), rs.Element(sec), add);

                // Step 内 Actions
                DiffMap("sfcAction", ls.Elements("Action"), rs.Elements("Action"),
                    a => $"{(string?)a.Attribute("ID") ?? "?"}:{(string?)a.Attribute("Name") ?? ""}", (la, ra) =>
                    {
                        var aPath = $"{sPath}/Action[{(string?)la.Attribute("ID") ?? "?"}:{(string?)la.Attribute("Name") ?? ""}]";
                        var laAttr = CanonicalAttrs(la);
                        var raAttr = CanonicalAttrs(ra);
                        if (laAttr != raAttr) add("sfcAction", "modified", aPath, laAttr, raAttr);
                        CompareSfcStSection($"{aPath}/Body", la.Element("Body"), ra.Element("Body"), add);
                    }, add, $"{sPath}/Action/");
            }, add, $"{rPath}/Step/");

        // 2) Transitions（含 Condition ST）
        DiffMap("sfcTransition", leftSfc.Elements("Transition"), rightSfc.Elements("Transition"),
            e => $"{(string?)e.Attribute("ID") ?? "?"}:{(string?)e.Attribute("Name") ?? ""}", (lt, rt) =>
            {
                var tPath = $"{rPath}/Transition[{(string?)lt.Attribute("ID") ?? "?"}:{(string?)lt.Attribute("Name") ?? ""}]";
                var lAttr = CanonicalAttrs(lt);
                var rAttr = CanonicalAttrs(rt);
                if (lAttr != rAttr) add("sfcTransition", "modified", tPath, lAttr, rAttr);
                CompareSfcStSection($"{tPath}/Condition", lt.Element("Condition"), rt.Element("Condition"), add);
            }, add, $"{rPath}/Transition/");

        // 3) Branches & Stops & TextBoxes
        foreach (var tag in new[] { "Branch", "Stop", "TextBox" })
        {
            DiffMap("sfc" + tag, leftSfc.Elements(tag), rightSfc.Elements(tag),
                e => (string?)e.Attribute("ID") ?? "?", (ln, rn) =>
                {
                    var p = $"{rPath}/{tag}[{(string?)ln.Attribute("ID") ?? "?"}]";
                    var lSig = CanonicalXml(ln);
                    var rSig = CanonicalXml(rn);
                    if (lSig != rSig) add("sfc" + tag, "modified", p, SummarizeFbdNode(ln), SummarizeFbdNode(rn));
                }, add, $"{rPath}/{tag}/");
        }

        // 4) DirectedLinks（按 FromID->ToID 对比）
        static string LinkKey(XElement l) => $"{(string?)l.Attribute("FromID") ?? "?"}->{(string?)l.Attribute("ToID") ?? "?"}";
        var lLinks = leftSfc.Elements("DirectedLink").Select(LinkKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rLinks = rightSfc.Elements("DirectedLink").Select(LinkKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var k in lLinks.Where(k => !rLinks.Contains(k)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            add("sfcLink", "removed", $"{rPath}/DirectedLink[{k}]", k, null);
        foreach (var k in rLinks.Where(k => !lLinks.Contains(k)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            add("sfcLink", "added", $"{rPath}/DirectedLink[{k}]", null, k);
    }

    static void CompareSfcStSection(string secPath, XElement? lSec, XElement? rSec,
        Action<string, string, string, object?, object?> add)
    {
        var lLines = lSec?.Element("STContent")?.Elements("Line").Select(ReadStLineText).ToList() ?? [];
        var rLines = rSec?.Element("STContent")?.Elements("Line").Select(ReadStLineText).ToList() ?? [];
        int max = Math.Max(lLines.Count, rLines.Count);
        for (int i = 0; i < max; i++)
        {
            var ll = i < lLines.Count ? lLines[i] : null;
            var rl = i < rLines.Count ? rLines[i] : null;
            if (ll is null) add("sfcStLine", "added", $"{secPath}:{i}", null, rl);
            else if (rl is null) add("sfcStLine", "removed", $"{secPath}:{i}", ll, null);
            else if (ll != rl) add("sfcStLine", "modified", $"{secPath}:{i}", ll, rl);
        }
    }

    static string ReadStLineText(XElement line)
    {
        var sections = line.Nodes().OfType<XCData>().ToArray();
        return sections.Length == 0 ? line.Value : string.Concat(sections.Select(s => s.Value));
    }

    // ---------------- Tags + Tag Comments + Member Docs ----------------
    static void CompareTagList(string scope, XElement? lTagsEl, XElement? rTagsEl,
        IReadOnlyList<TagDef> lt, IReadOnlyList<TagDef> rt,
        Action<string, string, string, object?, object?> add)
    {
        DiffMap("tag", lt, rt, x => x.Name, (l, r) =>
        {
            var lEl = FindNamed(lTagsEl, "Tag", l.Name);
            var rEl = FindNamed(rTagsEl, "Tag", r.Name);
            var lVal = CanonicalData(lEl?.Elements("Data"));
            var rVal = CanonicalData(rEl?.Elements("Data"));
            var lmeta = $"{l.TagType}|{l.DataType}|{l.Dimensions}|{l.AliasFor}|{l.Constant}|{l.ExternalAccess}|{lVal}";
            var rmeta = $"{r.TagType}|{r.DataType}|{r.Dimensions}|{r.AliasFor}|{r.Constant}|{r.ExternalAccess}|{rVal}";
            if (lmeta != rmeta)
                add("tag", "modified", $"{scope}/{l.Name}",
                    new { l.DataType, l.Dimensions, l.AliasFor, l.Constant, l.ExternalAccess, value = lVal },
                    new { r.DataType, r.Dimensions, r.AliasFor, r.Constant, r.ExternalAccess, value = rVal });

            CompareDocElement(lEl?.Element("Description"), rEl?.Element("Description"), "LocalizedDescription", "doc", $"{scope}/{l.Name}/Description", add);
            CompareTagComments($"{scope}/{l.Name}", lEl?.Element("Comments"), rEl?.Element("Comments"), add);
        }, add, scope + "/");
    }

    static void CompareTagComments(string tagPath, XElement? lComments, XElement? rComments,
        Action<string, string, string, object?, object?> add)
    {
        var lMap = ReadOperandComments(lComments);
        var rMap = ReadOperandComments(rComments);
        foreach (var op in lMap.Keys.Where(k => !rMap.ContainsKey(k)))
            add("doc", "removed", $"{tagPath}/Comment[{op}]", lMap[op], null);
        foreach (var op in rMap.Keys.Where(k => !lMap.ContainsKey(k)))
            add("doc", "added", $"{tagPath}/Comment[{op}]", null, rMap[op]);
        foreach (var op in lMap.Keys.Where(rMap.ContainsKey))
            if (!DocsEqual(lMap[op], rMap[op]))
                add("doc", "modified", $"{tagPath}/Comment[{op}]", lMap[op], rMap[op]);
    }

    static Dictionary<string, Dictionary<string, string>> ReadOperandComments(XElement? commentsEl)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (commentsEl is null) return result;
        foreach (var c in commentsEl.Elements("Comment"))
        {
            var op = (string?)c.Attribute("Operand");
            if (string.IsNullOrWhiteSpace(op)) continue;
            var doc = ReadDocMap(c, "LocalizedComment");
            if (doc is not null) result[op] = doc;
        }
        return result;
    }

    static void CompareMemberDocs(string dtName, XElement? lDtEl, XElement? rDtEl,
        Action<string, string, string, object?, object?> add)
    {
        var lMembers = lDtEl?.Element("Members")?.Elements("Member")
            .Where(m => !string.Equals((string?)m.Attribute("Hidden"), "true", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(m => (string?)m.Attribute("Name") ?? "", ProjectModel.Cmp) ?? new(ProjectModel.Cmp);
        var rMembers = rDtEl?.Element("Members")?.Elements("Member")
            .Where(m => !string.Equals((string?)m.Attribute("Hidden"), "true", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(m => (string?)m.Attribute("Name") ?? "", ProjectModel.Cmp) ?? new(ProjectModel.Cmp);
        foreach (var k in lMembers.Keys.Where(rMembers.ContainsKey))
            CompareDocElement(lMembers[k].Element("Description"), rMembers[k].Element("Description"),
                "LocalizedDescription", "doc", $"DataType:{dtName}.{k}/Description", add);
    }

    // ---------------- 文档与辅助方法 ----------------
    static Dictionary<string, string>? ReadDocMap(XElement? el, string localizedChildTag)
    {
        if (el is null) return null;
        var locs = el.Elements(localizedChildTag).ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (locs.Count > 0)
        {
            foreach (var l in locs)
                if ((string?)l.Attribute("Lang") is { Length: > 0 } lang)
                    map[lang] = l.Value.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(el.Value))
        {
            map["default"] = el.Value.Trim();
        }
        return map.Count == 0 ? null : map;
    }

    static bool DocsEqual(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var bv) || !string.Equals(kv.Value, bv, StringComparison.Ordinal))
                return false;
        return true;
    }

    static void CompareDocElement(XElement? lEl, XElement? rEl, string localizedChildTag, string category, string target,
        Action<string, string, string, object?, object?> add)
    {
        var lm = ReadDocMap(lEl, localizedChildTag);
        var rm = ReadDocMap(rEl, localizedChildTag);
        if (DocsEqual(lm, rm)) return;
        if (lm is null) add(category, "added", target, null, rm);
        else if (rm is null) add(category, "removed", target, lm, null);
        else add(category, "modified", target, lm, rm);
    }

    static void CompareAttr(XElement l, XElement r, string attr, string category, string target,
        Action<string, string, string, object?, object?> add)
    {
        var lv = (string?)l.Attribute(attr);
        var rv = (string?)r.Attribute(attr);
        if (!string.Equals(lv, rv, StringComparison.Ordinal))
            add(category, "modified", target, lv, rv);
    }

    static XElement? FindNamed(XElement? parent, string elementName, string name) =>
        parent?.Elements(elementName).FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));

    static XElement? FindAoiElement(XElement controller, string name) =>
        controller.Element("AddOnInstructionDefinitions")?.Elements()
            .FirstOrDefault(e => (e.Name == "AddOnInstructionDefinition" || e.Name == "EncodedData")
                && ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));

    static string CanonicalAttrs(XElement e) =>
        string.Join("|", e.Attributes().OrderBy(a => a.Name.LocalName, StringComparer.Ordinal).Select(a => $"{a.Name.LocalName}={a.Value}"));

    static string CanonicalXml(XElement e)
    {
        var attrs = CanonicalAttrs(e);
        if (!e.HasElements)
            return $"<{e.Name.LocalName} {attrs}>{e.Value.Trim()}</{e.Name.LocalName}>";
        var children = string.Join("", e.Elements().Select(CanonicalXml));
        return $"<{e.Name.LocalName} {attrs}>{children}</{e.Name.LocalName}>";
    }

    static string? CanonicalData(IEnumerable<XElement>? dataElements)
    {
        if (dataElements is null) return null;
        var list = dataElements.ToList();
        if (list.Count == 0) return null;
        // 优先取 Decorated 格式（人类可读且不依赖 L5K 二进制排版），否则回退到首个 Data 元素
        var chosen = list.FirstOrDefault(d => string.Equals((string?)d.Attribute("Format"), "Decorated", StringComparison.OrdinalIgnoreCase))
            ?? list[0];
        return CanonicalXml(chosen);
    }

    static void DiffMap<T>(string category, IEnumerable<T> left, IEnumerable<T> right, Func<T, string> key, Action<T, T> onBoth,
        Action<string, string, string, object?, object?> add, string prefix = "")
    {
        var lm = new Dictionary<string, T>(ProjectModel.Cmp);
        foreach (var item in left) lm.TryAdd(key(item), item);
        var rm = new Dictionary<string, T>(ProjectModel.Cmp);
        foreach (var item in right) rm.TryAdd(key(item), item);

        foreach (var k in lm.Keys.Where(k => !rm.ContainsKey(k))) add(category, "removed", prefix + k, k, null);
        foreach (var k in rm.Keys.Where(k => !lm.ContainsKey(k))) add(category, "added", prefix + k, null, k);
        foreach (var k in lm.Keys.Where(rm.ContainsKey)) onBoth(lm[k], rm[k]);
    }
}
