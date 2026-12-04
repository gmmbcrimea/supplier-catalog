using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace SupplierCatalog;

internal static partial class Importers
{
    private static void ApplyStoreFields(HtmlDocument document, Uri address, Product product, ref HtmlNode? imageNode)
    {
        var root = document.DocumentNode;
        if (IsSite(address, "eldorado.ru"))
        {
            var gallery = root.SelectSingleNode("//*[@data-testid='dti-product-gallery']");
            var image = gallery?.SelectSingleNode(".//img[@data-testid='image-carousel-image-0']");
            if (image is not null)
            {
                product.Name = First(Clean(image.GetAttributeValue("alt", "")), product.Name);
                imageNode ??= image;
            }
            var description = root.SelectSingleNode(
                "//*[@data-testid='dti-product-specs-description']//*[contains(@class,'_html_')]");
            product.Description = First(ReadParagraphs(description), product.Description);
            product.Price = First(product.Price, Clean(root.SelectSingleNode(
                "//*[@data-testid='dti-product-price-block-price-section']//*[contains(@class,'_priceMain_')]")?.InnerText ?? ""));
            product.Article = First(product.Article, Clean(root.SelectSingleNode(
                "//*[@data-testid='dti-product-specs-copy']/span[1]")?.InnerText ?? ""));
        }
        else if (IsSite(address, "komus.ru"))
        {
            var title = root.SelectSingleNode(
                "//*[contains(concat(' ',normalize-space(@class),' '),' product-detail-title-wrapper ') and @data-h1]");
            product.Name = First(Clean(title?.GetAttributeValue("data-h1", "") ?? ""), product.Name);
        }
        else if (IsSite(address, "stolplit.ru"))
        {
            var heading = root.SelectSingleNode("//h1[span[@class='article-value']]");
            var name = heading is null ? "" : Clean(string.Concat(
                heading.ChildNodes.Where(node => node.NodeType == HtmlNodeType.Text).Select(node => node.InnerText)));
            product.Name = First(name, product.Name);
        }
        else if (IsSite(address, "mosigra.ru") || IsSite(address, "hobbygames.ru"))
        {
            var galleryPhoto = document.GetElementbyId("lightSlider")?.SelectSingleNode(".//li/a[@href]");
            product.Photo = First(galleryPhoto?.GetAttributeValue("href", "") ?? "", product.Photo);
        }
        else if (IsSite(address, "eapteka.ru"))
        {
            product.Article = First(product.Article, Clean(root.SelectSingleNode("//*[@data-action='article']")?.InnerText ?? ""));
        }
        else if (IsSite(address, "chitai-gorod.ru"))
        {
            product.Price = First(product.Price, Clean(root.SelectSingleNode(
                "//*[contains(concat(' ',normalize-space(@class),' '),' product-offer-price__actual ')]")?.InnerText ?? ""));
        }
        product.Article = First(product.Article, Regex.Match(product.Specifications,
            @"^(?:код товара|ID товара):\s*([^\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase).Groups[1].Value.Trim());
    }

    private static bool IsZeroPrice(string value) =>
        decimal.TryParse(value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var price) && price == 0;
}
