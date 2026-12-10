// 内置常用 Rockwell I/O 模块目录（Vendor/ProductType/ProductCode/Major/Minor/Ports），
// 所有参数均核对自 Studio 5000 V37 真编译通过样本及 L5Sharp ModuleDefinitions.xml。
// 若设置了 ABMCP_MODULE_CATALOG 环境变量（或存在可选外部 ModuleDefinitions.xml），Search 可补充检索。
using System.Xml.Linq;

namespace AbMcp.Server;

public sealed record ModulePortDef(int Id, string Type, bool Upstream, int? BusSize = null);

public sealed record ModuleCatalogEntry(
    string CatalogNumber,
    string Family,
    string Category,
    string Description,
    int Vendor,
    int ProductType,
    int ProductCode,
    int Major,
    int Minor,
    IReadOnlyList<ModulePortDef> Ports,
    string Source = "builtin");

public static class ModuleCatalog
{
    public static readonly IReadOnlyList<ModuleCatalogEntry> Builtin =
    [
        // ---------- 通用以太网模块 ----------
        new("ETHERNET-MODULE", "Ethernet", "Generic", "通用 EtherNet/IP 模块（第三方变频器/激光/编码器/网关）",
            1, 0, 18, 1, 1, [new(2, "Ethernet", true)]),

        // ---------- 5069 Compact 5000 适配器与 I/O ----------
        new("5069-AEN2TR", "5069", "Adapter", "Compact 5000 双口 EtherNet/IP 适配器（最多 31 槽）",
            1, 12, 252, 3, 1, [new(2, "Ethernet", true), new(1, "5069", false, 32)]),
        new("5069-AENTR", "5069", "Adapter", "Compact 5000 EtherNet/IP 适配器（最多 31 槽）",
            1, 12, 317, 4, 1, [new(2, "Ethernet", true), new(1, "5069", false, 32)]),
        new("5069-IB16", "5069", "DigitalInput", "Compact 5000 16 点 24VDC 数字量输入",
            1, 7, 390, 2, 1, [new(1, "5069", true)]),
        new("5069-IB16F", "5069", "DigitalInput", "Compact 5000 16 点高速 24VDC 数字量输入",
            1, 7, 391, 3, 1, [new(1, "5069", true)]),
        new("5069-IA16", "5069", "DigitalInput", "Compact 5000 16 点 120/240VAC 数字量输入",
            1, 7, 1212, 3, 1, [new(1, "5069", true)]),
        new("5069-OB16", "5069", "DigitalOutput", "Compact 5000 16 点 24VDC 数字量输出",
            1, 7, 392, 2, 1, [new(1, "5069", true)]),
        new("5069-OB16F", "5069", "DigitalOutput", "Compact 5000 16 点高速 24VDC 数字量输出",
            1, 7, 393, 3, 1, [new(1, "5069", true)]),
        new("5069-OA16", "5069", "DigitalOutput", "Compact 5000 16 点 AC 数字量输出",
            1, 7, 1215, 3, 1, [new(1, "5069", true)]),
        new("5069-OW16", "5069", "DigitalOutput", "Compact 5000 16 点继电器输出",
            1, 7, 1214, 3, 1, [new(1, "5069", true)]),
        new("5069-IF8", "5069", "AnalogInput", "Compact 5000 8 通道电压/电流模拟量输入",
            1, 115, 312, 2, 1, [new(1, "5069", true)]),
        new("5069-IY4", "5069", "AnalogInput", "Compact 5000 4 通道通用模拟量/热电阻/热电偶输入",
            1, 115, 314, 2, 1, [new(1, "5069", true)]),
        new("5069-OF8", "5069", "AnalogOutput", "Compact 5000 8 通道电压/电流模拟量输出",
            1, 115, 313, 3, 1, [new(1, "5069", true)]),
        new("5069-OF4", "5069", "AnalogOutput", "Compact 5069 4 通道模拟量输出",
            1, 115, 320, 3, 1, [new(1, "5069", true)]),

        // ---------- 1734 POINT I/O ----------
        new("1734-AENT", "1734", "Adapter", "POINT I/O 单口 EtherNet/IP 适配器",
            1, 12, 108, 5, 1, [new(2, "Ethernet", true), new(1, "PointIO", false, 8)]),
        new("1734-AENTR", "1734", "Adapter", "POINT I/O 双口环网 EtherNet/IP 适配器",
            1, 12, 196, 5, 1, [new(2, "Ethernet", true), new(1, "PointIO", false, 8)]),
        new("1734-IB8", "1734", "DigitalInput", "POINT I/O 8 点 24VDC 数字量输入",
            1, 7, 216, 3, 1, [new(1, "PointIO", true)]),
        new("1734-OB8", "1734", "DigitalOutput", "POINT I/O 8 点 24VDC 数字量输出",
            1, 7, 232, 3, 1, [new(1, "PointIO", true)]),
        new("1734-OB8E", "1734", "DigitalOutput", "POINT I/O 8 点带电子保护 24VDC 数字量输出",
            1, 7, 218, 3, 1, [new(1, "PointIO", true)]),

        // ---------- 1756 ControlLogix 常用模块 ----------
        new("1756-EN2T", "1756", "Communication", "ControlLogix 单口 EtherNet/IP 桥接模块",
            1, 12, 166, 11, 1, [new(1, "ICP", true), new(2, "Ethernet", false)]),
        new("1756-EN2TR", "1756", "Communication", "ControlLogix 双口环网 EtherNet/IP 桥接模块",
            1, 12, 200, 11, 1, [new(1, "ICP", true), new(2, "Ethernet", false)]),
        new("1756-IB16", "1756", "DigitalInput", "ControlLogix 16 点 24VDC 数字量输入",
            1, 7, 11, 3, 1, [new(1, "ICP", true)]),
        new("1756-OB16E", "1756", "DigitalOutput", "ControlLogix 16 点带电子保护 24VDC 数字量输出",
            1, 7, 16, 3, 1, [new(1, "ICP", true)]),
        new("1756-IF8", "1756", "AnalogInput", "ControlLogix 8 通道模拟量输入",
            1, 10, 7, 2, 1, [new(1, "ICP", true)]),
        new("1756-OF8", "1756", "AnalogOutput", "ControlLogix 8 通道模拟量输出",
            1, 10, 9, 2, 1, [new(1, "ICP", true)]),

        // ---------- Kinetix CIP Motion 伺服驱动 ----------
        new("2198-H003-ERS", "2198", "MotionDrive", "Kinetix 5500 单轴 CIP Motion 伺服驱动器（独立母排）",
            1, 37, 46, 7, 1, [new(2, "Ethernet", true)]),
    ];

    static Lazy<List<ModuleCatalogEntry>> External => new(LoadExternal);

    static List<ModuleCatalogEntry> LoadExternal()
    {
        var list = new List<ModuleCatalogEntry>();
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("ABMCP_MODULE_CATALOG"),
        };
        var path = candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (path is null) return list;
        try
        {
            var doc = XDocument.Load(path);
            var byCat = new Dictionary<string, ModuleCatalogEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in doc.Root?.Elements("Module") ?? [])
            {
                var cat = (string?)m.Attribute("CatalogNumber");
                if (string.IsNullOrWhiteSpace(cat)) continue;
                int.TryParse((string?)m.Attribute("Vendor"), out var vendor);
                int.TryParse((string?)m.Attribute("ProductType"), out var pt);
                int.TryParse((string?)m.Attribute("ProductCode"), out var pc);
                int.TryParse((string?)m.Attribute("Major"), out var maj);
                int.TryParse((string?)m.Attribute("Minor"), out var min);
                var ports = m.Element("Ports")?.Elements("Port").Select(p =>
                {
                    int.TryParse((string?)p.Attribute("Id"), out var pid);
                    int? bus = int.TryParse((string?)p.Element("Bus")?.Attribute("Size"), out var bs) ? bs : null;
                    return new ModulePortDef(pid, (string?)p.Attribute("Type") ?? "",
                        string.Equals((string?)p.Attribute("Upstream"), "true", StringComparison.OrdinalIgnoreCase), bus);
                }).ToList() ?? [];
                var fam = cat.Contains('-') ? cat[..cat.IndexOf('-')] : "Other";
                var entry = new ModuleCatalogEntry(cat, fam, "ExternalCatalog", cat, vendor, pt, pc, maj, min, ports, "external");
                // 保留较新的主版本
                if (!byCat.TryGetValue(cat, out var prev) || entry.Major > prev.Major)
                    byCat[cat] = entry;
            }
            list.AddRange(byCat.Values);
        }
        catch { /* 外部目录不可读时静默回退内置目录 */ }
        return list;
    }

    public static IReadOnlyList<ModuleCatalogEntry> All()
    {
        var map = new Dictionary<string, ModuleCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in External.Value) map[e.CatalogNumber] = e;
        // 内置条目已实测验证，优先级更高
        foreach (var e in Builtin) map[e.CatalogNumber] = e;
        return map.Values.OrderBy(x => x.Family, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.CatalogNumber, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ModuleCatalogEntry? Find(string catalogNumber)
    {
        var q = catalogNumber.Trim();
        var hit = Builtin.FirstOrDefault(x => x.CatalogNumber.Equals(q, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit;
        // 去掉系列后缀 /A /B /C 匹配内置
        var slash = q.IndexOf('/');
        if (slash > 0)
        {
            var baseCat = q[..slash];
            hit = Builtin.FirstOrDefault(x => x.CatalogNumber.Equals(baseCat, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        hit = External.Value.FirstOrDefault(x => x.CatalogNumber.Equals(q, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit;
        // 若外部目录带 /A /B /C 而用户传了基础型号，取主版本最新的那条
        return External.Value
            .Where(x => x.CatalogNumber.StartsWith(q + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Major)
            .FirstOrDefault();
    }
}
