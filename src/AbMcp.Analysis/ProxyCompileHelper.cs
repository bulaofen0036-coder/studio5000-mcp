using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record ProxyConversionPlan(
    string SourceProcessor,
    string ProxyProcessor,
    IReadOnlyList<string> StrippedModules,
    XDocument ProxyFragmentDoc);

/// <summary>
/// 1769 (CompactLogix 5370) 空操作编译检测与 5069 代理转换辅助。
/// </summary>
public static class ProxyCompileHelper
{
    public const string DefaultProxyProcessor = "5069-L330ER";

    /// <summary>判断控制器是否属于 SDK Build 为空操作的 1769 (CompactLogix 5370) 系列。</summary>
    public static bool IsNoOpBuildProcessor(string? processorType) =>
        !string.IsNullOrWhiteSpace(processorType) &&
        processorType.Trim().StartsWith("1769-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 从源 1769 工程的整工程 L5X 中提取与硬件无关的业务定义（DataTypes、AOIs、Controller Tags、Programs、Tasks），
    /// 生成可局部导入到 5069 代理工程的 L5X 文档，并列出被剥离的 1769 硬件模块名。
    /// </summary>
    public static ProxyConversionPlan Build5069ProxyImportDoc(XDocument sourceDoc, string proxyControllerName, string proxyProcessor = DefaultProxyProcessor)
    {
        ArgumentNullException.ThrowIfNull(sourceDoc);
        var srcRoot = sourceDoc.Root ?? throw new InvalidDataException("源 L5X 缺少根元素");
        var srcCtrl = srcRoot.Element("Controller") ?? throw new InvalidDataException("源 L5X 缺少 Controller 元素");
        var srcProc = (string?)srcCtrl.Attribute("ProcessorType") ?? "";
        var swRev = (string?)srcRoot.Attribute("SoftwareRevision") ?? "37.00";

        var strippedModules = srcCtrl.Element("Modules")?.Elements("Module")
            .Select(m => (name: (string?)m.Attribute("Name") ?? "", cat: (string?)m.Attribute("CatalogNumber") ?? ""))
            .Where(x => !string.Equals(x.name, "Local", StringComparison.OrdinalIgnoreCase))
            .Select(x => string.IsNullOrEmpty(x.cat) ? x.name : $"{x.name} ({x.cat})")
            .ToList() ?? [];

        var ctrl = new XElement("Controller",
            new XAttribute("Use", "Context"),
            new XAttribute("Name", proxyControllerName));

        // 保留多语言配置属性，避免带多语言注释的工程导入代理后丢失语言上下文
        foreach (var langAttr in new[] { "ProjectLanguage", "CurrentProjectLanguage", "DefaultProjectLanguage" })
            if (srcCtrl.Attribute(langAttr) is { } a) ctrl.SetAttributeValue(langAttr, a.Value);

        void CopyTargetChildren(string sectionName, string itemName, Func<XElement, bool>? filter = null)
        {
            var srcSec = srcCtrl.Element(sectionName);
            if (srcSec is null) return;
            var items = srcSec.Elements(itemName).Where(e => filter is null || filter(e)).ToList();
            if (items.Count == 0) return;
            var dstSec = new XElement(sectionName, new XAttribute("Use", "Context"));
            foreach (var item in items)
            {
                var clone = new XElement(item);
                clone.SetAttributeValue("Use", "Target");
                dstSec.Add(clone);
            }
            ctrl.Add(dstSec);
        }

        CopyTargetChildren("DataTypes", "DataType");
        CopyTargetChildren("AddOnInstructionDefinitions", "AddOnInstructionDefinition");
        // 剔除直接指向被剥离 1769 本地模块 I/O（Local:x:...）的 Alias 标签，防止代理工程报模块缺失；保留其余全部标签
        CopyTargetChildren("Tags", "Tag", tag =>
        {
            var aliasFor = (string?)tag.Attribute("AliasFor");
            if (string.IsNullOrWhiteSpace(aliasFor)) return true;
            return !aliasFor.StartsWith("Local:", StringComparison.OrdinalIgnoreCase);
        });
        CopyTargetChildren("Programs", "Program");
        CopyTargetChildren("Tasks", "Task");

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement("RSLogix5000Content",
                new XAttribute("SchemaRevision", "1.0"),
                new XAttribute("SoftwareRevision", swRev),
                new XAttribute("TargetType", "Controller"),
                new XAttribute("ContainsContext", "true"),
                ctrl));

        return new ProxyConversionPlan(srcProc, proxyProcessor, strippedModules, doc);
    }
}
