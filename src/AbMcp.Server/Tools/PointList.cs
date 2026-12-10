using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server.Tools;

internal sealed record PointListConflict(int Row, string Point, string Code, string Message);
internal sealed record PointListModule(int Slot, string Name, string CatalogNumber, int ParentPortId);
internal sealed record PointListBinding(string Name, string Module, string CatalogNumber, int Channel);
internal sealed record PointListPlan(IReadOnlyList<PointListModule> Modules, IReadOnlyList<TagSpec> Tags,
    IReadOnlyList<PointListConflict> Conflicts, IReadOnlyList<PointListBinding> Bindings);

internal static partial class PointList
{
    // Studio 5000 V37 GetModule plus full L5X readback for each of these connection formats.
    private sealed record Profile(string SeriesCatalog, string Kind, int Channels)
    {
        public string Catalog => SeriesCatalog.Split('/')[0];
        public bool Analog => Kind is "AI" or "AO";
        public string Direction => Kind is "DI" or "AI" ? "I" : "O";
        public string DataType => Analog ? "REAL" : "BOOL";
        public string Member(int channel) => FormattableString.Invariant($"{(Analog ? "Ch" : "Pt")}{channel:D2}");
    }

    private static readonly Profile[] Profiles =
    [
        new("5069-IB16/A", "DI", 16), new("5069-OB16/A", "DO", 16),
        new("5069-IF8/A", "AI", 8), new("5069-OF8/A", "AO", 8),
        new("5069-IB16F/A", "DI", 16), new("5069-IA16/A", "DI", 16),
        new("5069-OB16F/B", "DO", 16), new("5069-OA16/A", "DO", 16), new("5069-OW16/A", "DO", 16),
        new("5069-IY4/A", "AI", 4), new("5069-OF4/A", "AO", 4),
    ];

    private static Profile? FindProfile(string model) => Profiles.FirstOrDefault(profile =>
        ProjectModel.Cmp.Equals(profile.Catalog, model) || ProjectModel.Cmp.Equals(profile.SeriesCatalog, model));

    private static XElement? Backplane(ProjectModel model) =>
        model.Modules.FirstOrDefault(module => ProjectModel.Cmp.Equals(module.Name, "Local"))?.Element
            .Elements("Ports").Elements("Port").FirstOrDefault(port =>
                (string?)port.Attribute("Upstream") == "false" && ProjectModel.Cmp.Equals((string?)port.Attribute("Type"), "5069"));

    internal static PointListPlan Plan(ProjectModel model, IReadOnlyList<PointListRow> rows)
    {
        var backplane = Backplane(model);
        var parentPort = (int?)backplane?.Attribute("Id");
        var busSize = (int?)backplane?.Element("Bus")?.Attribute("Size");
        var local = model.Modules.Where(module => ProjectModel.Cmp.Equals(module.ParentModule, "Local") &&
                module.ParentPortId == parentPort?.ToString(CultureInfo.InvariantCulture) && Integer(module.Address, out _))
            .ToLookup(module => int.Parse(module.Address!, CultureInfo.InvariantCulture));
        var modules = new Dictionary<int, PointListModule>();
        var requestedSlots = new Dictionary<int, (string Model, int Row)>();
        var addresses = new Dictionary<(int Slot, int Channel), int>();
        var names = new Dictionary<string, int>(ProjectModel.Cmp);
        var existingTags = model.ControllerTags.ToDictionary(tag => tag.Name, ProjectModel.Cmp);
        var tags = new List<TagSpec>();
        var conflicts = new List<PointListConflict>();
        var bindings = new List<PointListBinding>();

        foreach (var row in rows)
        {
            var count = conflicts.Count;
            void Conflict(string code, string message) => conflicts.Add(new(row.Number, row.Name, code, message));
            if (row.Error is not null)
            {
                Conflict("INVALID_ROW", row.Error);
                continue;
            }

            var kind = row.Kind.ToUpperInvariant();
            var defaultProfile = Profiles.FirstOrDefault(profile => profile.Kind == kind);
            var profile = row.Model.Length == 0 ? defaultProfile : FindProfile(row.Model);
            if (defaultProfile is null) Conflict("INVALID_KIND", "类型须为 DI、DO、AI 或 AO。");
            if (row.Model.Length > 0 && profile is null)
                Conflict(ModuleCatalog.Find(row.Model) is null ? "UNKNOWN_MODEL" : "UNSUPPORTED_MODEL",
                    $"型号 {row.Model} 未找到已回读验证的 5069 点位格式。");
            if (profile is not null && profile.Kind != kind)
                Conflict("MODEL_KIND_MISMATCH", $"{profile.Catalog} 的点位类型是 {profile.Kind}。");

            var slotOk = Integer(row.Slot, out var slot) && slot > 0 && (busSize is null || slot < busSize);
            if (parentPort is null) Conflict("NO_5069_BACKPLANE", "当前控制器没有可用的本地 5069 背板端口。");
            if (!slotOk) Conflict("INVALID_SLOT", busSize is { } size ? $"槽号须为 1 至 {size - 1} 的整数。" : "槽号须为正整数。");
            var channelOk = Integer(row.Channel, out var channel) && channel >= 0 && (profile is null || channel < profile.Channels);
            if (!channelOk) Conflict("CHANNEL_OUT_OF_RANGE", profile is null ? "通道须为非负整数。"
                : $"{profile.Catalog} 的通道范围为 0 至 {profile.Channels - 1}。");

            var analog = kind is "AI" or "AO";
            var pointNames = analog ? new[] { row.Name, row.Name + "_EUMin", row.Name + "_EUMax" } : [row.Name];
            foreach (var name in pointNames)
            {
                try { WriteTools.RequireTagName(name, "标签名"); }
                catch (UserError e) { Conflict("INVALID_NAME", e.Message); }
                if (names.TryGetValue(name, out var firstRow))
                    Conflict("DUPLICATE_NAME", $"标签 {name} 与第 {firstRow} 行重名。");
                else names.Add(name, row.Number);
                if (existingTags.ContainsKey(name))
                    Conflict("TAG_EXISTS", $"控制器已有标签 {name}。");
            }

            float low = 0, high = 0;
            if (analog && (!Number(row.Low, out low) || !Number(row.High, out high) || low >= high))
                Conflict("INVALID_RANGE", "模拟量需要有效的 REAL 量程，且下限小于上限。");
            try
            {
                XmlConvert.VerifyXmlChars(row.Description);
                XmlConvert.VerifyXmlChars(row.Unit);
            }
            catch (XmlException)
            {
                Conflict("INVALID_TEXT", "描述或单位包含 L5X 无法保存的控制字符。");
            }

            if (!slotOk || profile is null || parentPort is null) continue;
            if (requestedSlots.TryGetValue(slot, out var previous) && !ProjectModel.Cmp.Equals(previous.Model, profile.Catalog))
                Conflict("SLOT_MODEL_CONFLICT", $"槽位 {slot} 在第 {previous.Row} 行已指定为 {previous.Model}。");
            else requestedSlots.TryAdd(slot, (profile.Catalog, row.Number));

            if (channelOk && !addresses.TryAdd((slot, channel), row.Number))
                Conflict("DUPLICATE_CHANNEL", $"槽位 {slot} 通道 {channel} 已用于第 {addresses[(slot, channel)]} 行。");

            var occupants = local[slot].ToList();
            var existing = occupants.FirstOrDefault();
            var moduleName = FormattableString.Invariant($"IO_Slot_{slot:D2}");
            if (occupants.Count > 1 || existing is not null && !ProjectModel.Cmp.Equals(FindProfile(existing.CatalogNumber)?.Catalog, profile.Catalog))
                Conflict("SLOT_OCCUPIED", $"槽位 {slot} 已被 {string.Join("、", occupants.Select(module => $"{module.Name} ({module.CatalogNumber})"))} 占用。");
            else if (existing is null && model.Modules.Any(module => ProjectModel.Cmp.Equals(module.Name, moduleName)))
                Conflict("MODULE_NAME_EXISTS", $"拟建模块名 {moduleName} 已用于其他位置。");
            else if (channelOk && existing is not null && !HasPoint(existing, profile, channel))
                Conflict("IO_MEMBER_MISSING", $"槽位 {slot} 的现有连接没有 {profile.Direction}.{profile.Member(channel)}.Data（{profile.DataType}）。");

            if (conflicts.Count != count) continue;
            if (existing is null) modules.TryAdd(slot, new(slot, moduleName, profile.Catalog, parentPort.Value));
            var address = FormattableString.Invariant($"Local:{slot}:{profile.Direction}.{profile.Member(channel)}.Data");
            tags.Add(new(row.Name, Description: row.Description.Length == 0 ? $"{row.Name} ({kind}, {address})" : row.Description,
                AliasFor: address));
            bindings.Add(new(row.Name, existing?.Name ?? moduleName, profile.Catalog, channel));
            if (analog)
            {
                var unit = row.Unit.Length == 0 ? "" : $" ({row.Unit})";
                tags.Add(new(row.Name + "_EUMin", "REAL", Description: $"{row.Name} 工程量程下限{unit}", Value: JsonSerializer.SerializeToElement(low)));
                tags.Add(new(row.Name + "_EUMax", "REAL", Description: $"{row.Name} 工程量程上限{unit}", Value: JsonSerializer.SerializeToElement(high)));
            }
        }
        return new(modules.Values.OrderBy(module => module.Slot).ToArray(), tags, conflicts, bindings);
    }

    private static bool Integer(string? text, out int value) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    private static bool Number(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static bool HasPoint(ModuleDef module, Profile profile, int channel)
    {
        var connections = module.Element.Elements("Communications").Elements("Connections").Elements("Connection").ToArray();
        return connections.Where(connection => connections.Length == 1 || (string?)connection.Attribute("Name") is null or "" or "Standard")
            .Elements(profile.Direction == "I" ? "InputTag" : "OutputTag").Elements("Data")
            .Where(data => (string?)data.Attribute("Format") == "Decorated")
            .Elements("Structure").Elements("StructureMember")
            .Where(point => ProjectModel.Cmp.Equals((string?)point.Attribute("Name"), profile.Member(channel)))
            .Elements("DataValueMember").Any(value => ProjectModel.Cmp.Equals((string?)value.Attribute("Name"), "Data")
                && ProjectModel.Cmp.Equals((string?)value.Attribute("DataType"), profile.DataType));
    }

    internal static XDocument Fragment(ProjectModel model, PointListPlan plan)
    {
        var builder = new L5xBuilder(model.ControllerName, model.SoftwareRevision.Length > 0 ? model.SoftwareRevision : "37.00");
        var modules = plan.Modules.Select(module => builder.StandardModule(module.Name, ModuleCatalog.Find(module.CatalogNumber)!,
            module.Slot.ToString(CultureInfo.InvariantCulture), "Local", module.ParentPortId, null, null, null,
            false, false, "Disabled", null).Descendants("Module").Single());
        var tags = plan.Tags.Select(tag => L5xBuilder.TagElement(tag, "Target", model));
        return builder.Doc("Controller", new[]
        {
            plan.Modules.Count > 0 ? L5xBuilder.Ctx("Modules", modules) : null,
            L5xBuilder.Ctx("Tags", tags),
        });
    }

    internal static IReadOnlyList<string> ReadbackErrors(ProjectModel model, PointListPlan plan)
    {
        var errors = new List<string>();
        foreach (var module in plan.Modules)
            if (!model.Modules.Any(m => ProjectModel.Cmp.Equals(m.Name, module.Name) &&
                ProjectModel.Cmp.Equals(FindProfile(m.CatalogNumber)?.Catalog, module.CatalogNumber) &&
                Integer(m.Address, out var slot) && slot == module.Slot))
                errors.Add($"模块 {module.Name} 的型号或槽号与计划不符。");

        var modules = model.Modules.ToDictionary(module => module.Name, ProjectModel.Cmp);
        foreach (var binding in plan.Bindings)
            if (!modules.TryGetValue(binding.Module, out var module) ||
                !HasPoint(module, FindProfile(binding.CatalogNumber)!, binding.Channel))
                errors.Add($"标签 {binding.Name} 的目标点没有在模块 {binding.Module} 的 I/O 数据中回读到。");

        var elements = model.Doc.Root!.Element("Controller")!.Elements("Tags").Elements("Tag")
            .ToDictionary(tag => (string)tag.Attribute("Name")!, ProjectModel.Cmp);
        foreach (var tag in plan.Tags)
        {
            if (!elements.TryGetValue(tag.Name, out var element))
            {
                errors.Add($"找不到标签 {tag.Name}。");
                continue;
            }
            if (!ProjectModel.Cmp.Equals((string?)element.Attribute("TagType") ?? "Base", L5xBuilder.InferTagType(tag)) ||
                !ProjectModel.Cmp.Equals((string?)element.Attribute("AliasFor"), tag.AliasFor) ||
                !string.Equals(element.Element("Description")?.Value.Trim(), tag.Description, StringComparison.Ordinal) ||
                tag.Value is { } expected && (ReadTools.DecodeData(element) is not string value ||
                    !Number(value, out var readback) || readback != expected.GetSingle()))
                errors.Add($"标签 {tag.Name} 的别名、描述或初值与计划不符。");
        }
        return errors;
    }
}
