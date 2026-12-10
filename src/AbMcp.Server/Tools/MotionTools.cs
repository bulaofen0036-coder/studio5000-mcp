using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class MotionTools
{
    private static readonly HashSet<string> MotionTypes = new(
        ["MOTION_GROUP", "AXIS_VIRTUAL", "AXIS_CIP_DRIVE", "COORDINATE_SYSTEM", "CAM", "CAM_PROFILE"],
        ProjectModel.Cmp);

    [McpServerTool(Name = "GetMotionConfig", ReadOnly = true), Description("读控制器的运动组、轴、坐标系、CAM 和 CAM_PROFILE，含 SDK 导出的参数。")]
    public static Task<CallToolResult> GetMotionConfig(Session s, string? name = null) =>
        Tool.Run(s, nameof(GetMotionConfig), async _ =>
        {
            var model = await s.ModelAsync();
            var tags = Tags(model).Where(tag => MotionTypes.Contains((string?)tag.Attribute("DataType") ?? "") &&
                (name is null || ProjectModel.Cmp.Equals((string?)tag.Attribute("Name"), name))).ToArray();
            if (name is not null && tags.Length == 0) throw new UserError($"没有运动对象 {name}");
            return new { total = tags.Length, objects = tags.Select(GraphRoutineTools.ReadElement) };
        });

    [McpServerTool(Name = "ConfigureMotionGroup"), Description("创建运动组或用 replace=true 调整已有组。coarseUpdateUs 为基准更新周期（微秒）。")]
    public static Task<CallToolResult> ConfigureMotionGroup(Session s, string name, int coarseUpdateUs = 3000,
        bool replace = false, string? description = null) => Tool.Run(s, nameof(ConfigureMotionGroup), async _ =>
    {
        Ops.RequireName(name, "运动组");
        if (coarseUpdateUs is < 500 or > 32000) throw new UserError("coarseUpdateUs 必须在 500..32000 微秒内");
        var model = await s.ModelAsync();
        var old = Existing(model, name);
        if (old is not null && (!replace || (string?)old.Attribute("DataType") != "MOTION_GROUP"))
            throw new UserError($"标签 {name} 已存在。更新已有运动组须传 replace=true。");
        var tag = old is null ? MotionTag(name, "MOTION_GROUP", new XElement("Data", new XAttribute("Format", "MotionGroup"),
            new XElement("MotionGroupParameters", new XAttribute("GroupType", "Warning Enabled"), new XAttribute("PhaseShift", 0),
                new XAttribute("GeneralFaultType", "Non Major Fault"), new XAttribute("AutoTagUpdate", "Enabled"))), description)
            : new XElement(old);
        tag.SetAttributeValue("Use", "Target");
        var parameters = tag.Elements("Data").Elements("MotionGroupParameters").SingleOrDefault()
            ?? throw new UserError("找不到现有运动组参数");
        parameters.SetAttributeValue("CoarseUpdatePeriod", coarseUpdateUs);
        if (description is not null) L5xBuilder.SetTagChildInOrder(tag, "Description", L5xBuilder.Cdata("Description", description));
        return await ImportMotion(s, "motion_group", [tag], old is not null);
    });

    [McpServerTool(Name = "CreateAxis"), Description("""
        创建并关联 AXIS_VIRTUAL 或 AXIS_CIP_DRIVE 轴。
        - AXIS_VIRTUAL：纯离线虚拟轴，仅需指定 name 和 group。
        - AXIS_CIP_DRIVE：需支持 CIP Motion 的控制器（如 1756-L8xE / 5069-L3xxERM）及已通过 AddModule 添加的 CIP 驱动模块（driveModule，如 2198-H003-ERS）；channel 默认为 1（生成 MotionModule="<driveModule>:Ch<channel>"）。也兼容传入外部 V37 单轴导出 axisTemplate。离线创建的 CIP 轴未选电机，在 Studio 5000 GUI 里还要选电机和设限值。
        """)]
    public static Task<CallToolResult> CreateAxis(Session s, string name, string group, string axisType = "AXIS_VIRTUAL",
        double conversionConstant = 8000, string positionUnits = "Position Units", double maximumSpeed = 10,
        double maximumAcceleration = 100, double maximumDeceleration = 100, string? driveModule = null,
        string? axisTemplate = null, int channel = 1) =>
        Tool.Run(s, nameof(CreateAxis), async _ =>
        {
            Ops.RequireName(name, "轴标签");
            var model = await s.ModelAsync();
            var motionGroup = RequireMotionGroup(model, group);
            RequireNew(model, name);
            if (ProjectModel.Cmp.Equals(axisType, "AXIS_CIP_DRIVE"))
            {
                if (channel is < 1 or > 8) throw new UserError("channel 必须在 1..8 之间");
                var module = model.Modules.FirstOrDefault(m => ProjectModel.Cmp.Equals(m.Name, driveModule));
                if (module is null)
                    throw new UserError("AXIS_CIP_DRIVE 需先配置支持 CIP Motion 的 AOP 驱动模块（如 AddModule 添加 2198-H003-ERS），并指定 driveModule。");
                var expectedMotionModule = $"{module.Name}:Ch{channel}";

                if (!string.IsNullOrWhiteSpace(axisTemplate))
                {
                    if (!File.Exists(axisTemplate))
                        throw new UserError($"找不到 axisTemplate 文件：{axisTemplate}");
                    var source = XDocument.Load(axisTemplate);
                    var controller = source.Root?.Element("Controller");
                    var sourceAxis = controller?.Elements("Tags").Elements("Tag").Where(t =>
                        (string?)t.Attribute("DataType") == "AXIS_CIP_DRIVE" && (string?)t.Attribute("Use") == "Target").ToArray();
                    if (source.Root?.Name != "RSLogix5000Content" ||
                        !((string?)source.Root.Attribute("SoftwareRevision") ?? "").StartsWith("37.", StringComparison.Ordinal) ||
                        sourceAxis is not { Length: 1 })
                        throw new UserError("axisTemplate 必须是包含唯一 AXIS_CIP_DRIVE 目标轴的 V37 L5X");
                    var cipAxis = new XElement(sourceAxis[0]);
                    var axisParameters = cipAxis.Elements("Data").Elements("AxisParameters").SingleOrDefault();
                    var originalMotionMod = (string?)axisParameters?.Attribute("MotionModule") ?? "";
                    var originalModule = originalMotionMod.Split(':')[0];
                    var sourceModule = controller!.Elements("Modules").Elements("Module").FirstOrDefault(m =>
                        ProjectModel.Cmp.Equals((string?)m.Attribute("Name"), originalModule));
                    if (axisParameters is null || axisParameters.Attribute("AxisID") is null || sourceModule is null ||
                        !ProjectModel.Cmp.Equals((string?)sourceModule.Attribute("CatalogNumber"), module.CatalogNumber))
                        throw new UserError("axisTemplate 须包含 AxisID 和绑定的驱动模块，驱动型号须与目标模块一致。");
                    var targetMotionMod = originalMotionMod.Contains(':')
                        ? $"{module.Name}:{originalMotionMod.Split(':', 2)[1]}"
                        : expectedMotionModule;
                    if (Tags(model).Elements("Data").Elements("AxisParameters").Any(a =>
                        ProjectModel.Cmp.Equals((string?)a.Attribute("MotionModule"), targetMotionMod)))
                        throw new UserError($"驱动模块通道 {targetMotionMod} 已绑定轴");
                    cipAxis.SetAttributeValue("Name", name);
                    axisParameters.SetAttributeValue("MotionGroup", motionGroup);
                    axisParameters.SetAttributeValue("MotionModule", targetMotionMod);
                    return await ImportMotion(s, "axis_cip_drive", [cipAxis]);
                }

                // 无外部模板：使用内置 V37 CIP Motion 轴模板直接绑定 <driveModule>:Ch<channel>
                if (!double.IsFinite(conversionConstant) || conversionConstant is < 1 or > 1e9 ||
                    !Positive(maximumSpeed, maximumAcceleration, maximumDeceleration) || string.IsNullOrWhiteSpace(positionUnits))
                    throw new UserError("轴转换常数须在 1..1e9 内，单位非空，速度和加减速度须为有限正数。");
                if (Tags(model).Elements("Data").Elements("AxisParameters").Any(a =>
                    ProjectModel.Cmp.Equals((string?)a.Attribute("MotionModule"), expectedMotionModule)))
                    throw new UserError($"驱动模块通道 {expectedMotionModule} 已绑定轴");
                var cipParams = CipMotionTemplates.BuildAxisCipDriveParameters(
                    motionGroup, module.Name, channel, conversionConstant, positionUnits,
                    maximumSpeed, maximumAcceleration, maximumDeceleration);
                var cipTag = MotionTag(name, "AXIS_CIP_DRIVE", new XElement("Data", new XAttribute("Format", "Axis"), cipParams));
                return await ImportMotion(s, "axis_cip_drive", [cipTag]);
            }
            if (!ProjectModel.Cmp.Equals(axisType, "AXIS_VIRTUAL")) throw new UserError($"不支持的轴类型 {axisType}");
            if (!double.IsFinite(conversionConstant) || conversionConstant is < 1 or > 1e9 ||
                !Positive(maximumSpeed, maximumAcceleration, maximumDeceleration) || string.IsNullOrWhiteSpace(positionUnits))
                throw new UserError("虚拟轴转换常数须在 1..1e9 内，单位非空，速度和加减速度须为有限正数。");
            var tag = MotionTag(name, "AXIS_VIRTUAL", new XElement("Data", new XAttribute("Format", "Axis"),
                new XElement("AxisParameters", new XAttribute("MotionGroup", motionGroup), new XAttribute("ConversionConstant", conversionConstant),
                    new XAttribute("OutputCamExecutionTargets", 0), new XAttribute("AxisState", "Axis-Ready"),
                    new XAttribute("PositionUnits", positionUnits), new XAttribute("AverageVelocityTimebase", 0.25),
                    new XAttribute("RotaryAxis", "Linear"), new XAttribute("PositionUnwind", Math.Round(conversionConstant)),
                    new XAttribute("HomeMode", "Active"), new XAttribute("HomeDirection", "Bi-directional Forward"),
                    new XAttribute("HomeSequence", "Immediate"), new XAttribute("HomeConfigurationBits", "16#0000_0000"),
                    new XAttribute("HomePosition", 0.0), new XAttribute("HomeOffset", 0.0),
                    new XAttribute("MaximumSpeed", maximumSpeed), new XAttribute("MaximumAcceleration", maximumAcceleration),
                    new XAttribute("MaximumDeceleration", maximumDeceleration), new XAttribute("ProgrammedStopMode", "Fast Stop"),
                    new XAttribute("MasterInputConfigurationBits", 1), new XAttribute("MasterPositionFilterBandwidth", 0.1),
                    new XAttribute("MaximumAccelerationJerk", 3000.0), new XAttribute("MaximumDecelerationJerk", 3000.0),
                    new XAttribute("DynamicsConfigurationBits", 3))));
            return await ImportMotion(s, "axis", [tag]);
        });

    [McpServerTool(Name = "CreateCoordinateSystem"), Description("创建 1 至 3 轴的 Cartesian 坐标系。axes 为现有同组轴的 JSON 名称数组。")]
    public static Task<CallToolResult> CreateCoordinateSystem(Session s, string name, string group, string axes,
        string units = "Coordination Units", double maximumSpeed = 100, double maximumAcceleration = 1000,
        double maximumDeceleration = 1000) => Tool.Run(s, nameof(CreateCoordinateSystem), async _ =>
    {
        Ops.RequireName(name, "坐标系");
        var names = J.Parse<string[]>(axes, "axes");
        if (names.Length is < 1 or > 3 || names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(ProjectModel.Cmp).Count() != names.Length ||
            !Positive(maximumSpeed, maximumAcceleration, maximumDeceleration) || string.IsNullOrWhiteSpace(units))
            throw new UserError("坐标系需要 1..3 个不同的轴、有效单位及有限正数的动态参数");
        var model = await s.ModelAsync();
        RequireNew(model, name);
        var motionGroup = RequireMotionGroup(model, group);
        var axisNames = names.Select(n =>
        {
            var tag = Existing(model, n);
            var associated = (string?)tag?.Elements("Data").Elements("AxisParameters").SingleOrDefault()?.Attribute("MotionGroup");
            if (!ProjectModel.Cmp.Equals(associated, motionGroup) || tag is null)
                throw new UserError($"轴 {n} 未绑定到运动组 {group}");
            return (string)tag.Attribute("Name")!;
        }).ToArray();
        var tag = MotionTag(name, "COORDINATE_SYSTEM", new XElement("Data", new XAttribute("Format", "CoordinateSystem"),
            new XElement("CoordinateSystemParameters", new XAttribute("MotionGroupInstance", motionGroup), new XAttribute("SystemType", "Cartesian"),
                new XAttribute("Dimension", names.Length), new XAttribute("Axes", string.Join(' ', axisNames)),
                new XAttribute("MaximumPendingMoves", 1), new XAttribute("CoordinationMode", Repeat("Primary")),
                new XAttribute("CoordinationUnits", units), new XAttribute("ConversionRatioNumerator", Repeat("1.0")),
                new XAttribute("ConversionRatioDenominator", Repeat("1")), new XAttribute("CoordinateSystemAutoTagUpdate", "Enabled"),
                new XAttribute("MaximumSpeed", maximumSpeed), new XAttribute("MaximumAcceleration", maximumAcceleration),
                new XAttribute("MaximumDeceleration", maximumDeceleration), new XAttribute("ActualPositionTolerance", 0.01),
                new XAttribute("CommandPositionTolerance", 180.0), new XAttribute("TransformDimension", 0),
                new XAttribute("DynamicsConfigurationBits", 7), new XAttribute("MaximumAccelerationJerk", 100000.0),
                new XAttribute("MaximumDecelerationJerk", 100000.0))));
        return await ImportMotion(s, "coordinate_system", [tag]);

        string Repeat(string value) => string.Join(' ', Enumerable.Repeat(value, names.Length));
    });

    private sealed record CamPoint(float Master, float Slave, int SegmentType = 0);

    [McpServerTool(Name = "WriteCamProfile"), Description("""
        创建 CAM 点表及 CAM_PROFILE 输出数组。points 为 [{"master":0,"slave":0,"segmentType":0},{"master":10,"slave":20}]。
        segmentType 0 线性或 1 三次。生成的输出数组由 Logix MCCP 在运行时计算。
        """)]
    public static Task<CallToolResult> WriteCamProfile(Session s, string name, string points, string? camName = null) =>
        Tool.Run(s, nameof(WriteCamProfile), async _ =>
        {
            Ops.RequireName(name, "CAM_PROFILE 标签");
            camName ??= name + "_Points";
            Ops.RequireName(camName, "CAM 点表标签");
            if (ProjectModel.Cmp.Equals(camName, name)) throw new UserError("CAM 与 CAM_PROFILE 标签名须不同");
            var rows = J.Parse<CamPoint[]>(points, "points");
            if (rows.Length < 2 || rows.Any(r => !float.IsFinite(r.Master) || !float.IsFinite(r.Slave) || r.SegmentType is not (0 or 1)) ||
                rows.Skip(1).Where((row, i) => row.Master <= rows[i].Master).Any())
                throw new UserError("CAM 至少需要两个有限点，Master 递增，SegmentType 为 0 或 1");
            var model = await s.ModelAsync();
            RequireNew(model, name);
            RequireNew(model, camName);
            var source = MotionTag(camName, "CAM", new XElement("Data", new XAttribute("Format", "Decorated"),
                new XElement("Array", new XAttribute("DataType", "CAM"), new XAttribute("Dimensions", rows.Length),
                    rows.Select((r, i) => new XElement("Element", new XAttribute("Index", $"[{i}]"),
                        new XElement("Structure", new XAttribute("DataType", "CAM"),
                            Scalar("Master", "REAL", "Float", r.Master), Scalar("Slave", "REAL", "Float", r.Slave),
                            Scalar("SegmentType", "DINT", "Decimal", r.SegmentType)))))));
            source.SetAttributeValue("Dimensions", rows.Length);
            var profile = MotionTag(name, "CAM_PROFILE", null);
            profile.SetAttributeValue("Dimensions", rows.Length);
            var import = await ImportMotion(s, "cam", [source, profile]);
            return new { cam = camName, profile = name, points = rows.Length, calculated = false, import };
        });

    private static XElement Scalar(string name, string type, string radix, object value) =>
        new("DataValueMember", new XAttribute("Name", name), new XAttribute("DataType", type),
            new XAttribute("Radix", radix), new XAttribute("Value", value is IFormattable v
                ? v.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : value.ToString()!));

    private static XElement MotionTag(string name, string type, XElement? data, string? description = null) =>
        new("Tag", new XAttribute("Use", "Target"), new XAttribute("Name", name), new XAttribute("TagType", "Base"),
            new XAttribute("DataType", type), description is null ? null : L5xBuilder.Cdata("Description", description), data);

    private static IEnumerable<XElement> Tags(ProjectModel m) => m.Doc.Root!.Elements("Controller").Elements("Tags").Elements("Tag");
    private static XElement? Existing(ProjectModel m, string name) =>
        Tags(m).FirstOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), name));
    private static void RequireNew(ProjectModel m, string name)
    {
        if (Existing(m, name) is not null) throw new UserError($"控制器标签 {name} 已存在");
    }
    private static string RequireMotionGroup(ProjectModel m, string name) =>
        m.FindControllerTag(name) is { DataType: "MOTION_GROUP" } group ? group.Name : throw new UserError($"没有运动组 {name}");
    private static bool Positive(params double[] numbers) => numbers.All(n => double.IsFinite(n) && n > 0);

    private static async Task<object> ImportMotion(Session s, string prefix, XElement[] tags, bool replace = false)
    {
        var builder = await Ops.Builder(s);
        var import = await Ops.ImportFragment(s, builder.Doc("Controller", L5xBuilder.Ctx("Tags", tags)), prefix, overwrite: replace);
        foreach (var tag in tags) s.MarkChanged("motion", null, null, (string)tag.Attribute("Name")!);
        var model = await s.ModelAsync();
        var readback = tags.Select(tag =>
        {
            var name = (string)tag.Attribute("Name")!;
            var actual = Existing(model, name);
            if (actual is null || (string?)actual.Attribute("DataType") != (string?)tag.Attribute("DataType"))
                throw new UserError($"SDK 回读缺少运动对象 {name} 或类型不符");
            foreach (var attribute in tag.Elements("Data").Elements().Attributes().Where(a =>
                a.Name.LocalName is "MotionModule" or "MotionGroup" or "AxisID" or "MotionGroupInstance" or "Axes" or "CoarseUpdatePeriod"))
            {
                var returned = (string?)actual.Elements("Data").Elements(attribute.Parent!.Name).SingleOrDefault()?.Attribute(attribute.Name);
                if (!ProjectModel.Cmp.Equals(returned, attribute.Value))
                    throw new UserError($"SDK 回读的 {name}.{attribute.Name} 为 {returned ?? "(空)"}，期望 {attribute.Value}");
            }
            return GraphRoutineTools.ReadElement(actual);
        }).ToArray();
        return new { import, objects = readback };
    }
}
