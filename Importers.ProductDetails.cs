using System.Text;
using System.Text.Json;
using HtmlAgilityPack;

namespace SupplierCatalog;

internal static partial class Importers
{
    private static string[] GarminSpecifications(HtmlDocument document, Product product)
    {
        const string marker = "var GarminAppBootstrap =";
        var source = document.DocumentNode.Descendants("script").Select(node => node.InnerText)
            .FirstOrDefault(text => text.Contains(marker, StringComparison.Ordinal));
        if (source is null) return [];

        try
        {
            var start = source.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(source[start..]));
            using var state = JsonDocument.ParseValue(ref reader);
            var root = state.RootElement;
            var sku = Value(Get(root, "sku"));
            if (sku.Length == 0) return [];
            var variant = Get(Get(root, "skus"), sku);
            if (Value(Get(variant, "productId")) != Value(Get(root, "productId"))) return [];
            product.Article = sku;
            var table = Value(Get(Get(Get(variant, "tabs"), "specsTab"), "content"));
            if (table.Length == 0) return [];
            var fragment = new HtmlDocument();
            fragment.LoadHtml(table);
            return fragment.DocumentNode.Descendants("tr").Select(row =>
            {
                var (name, value) = ReadParameter(row);
                return Specification(name, value, "");
            }).Where(spec => spec.Length > 0).ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static IEnumerable<string> BoardGameSpecifications(HtmlDocument document)
    {
        var gallery = document.GetElementbyId("lightSlider")?.ParentNode;
        var tags = gallery?.SelectNodes(
            ".//*[contains(concat(' ',normalize-space(@class),' '),' product-gallery-tags ')]" +
            "//*[contains(concat(' ',normalize-space(@class),' '),' product-tag ')]");
        foreach (var tag in tags ?? Enumerable.Empty<HtmlNode>())
        {
            var value = Clean(tag.SelectSingleNode(
                "./*[contains(concat(' ',normalize-space(@class),' '),' product-tag__label ')]")?.InnerText ?? "");
            if (value.Length == 0) continue;
            var label = tag.SelectSingleNode("./*[contains(@class,'icon-member-svg')]") is not null ? "Количество игроков" :
                tag.SelectSingleNode("./*[contains(@class,'icon-time-svg')]") is not null ? "Время партии, мин" : "";
            if (label.Length > 0) yield return Specification(label, value, "");
        }
    }
}
