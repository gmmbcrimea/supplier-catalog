using System.Text.Json;
using Microsoft.UI.Xaml.Controls;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private static string? DnsProductId(Uri address)
    {
        if (address.IdnHost is not ("dns-shop.ru" or "www.dns-shop.ru")) return null;
        var segments = address.AbsolutePath.Split('/');
        return segments.Length >= 3 && segments[1].Equals("product", StringComparison.OrdinalIgnoreCase)
            && segments[2].Length > 0 ? segments[2].ToLowerInvariant() : null;
    }

    private sealed record DnsSnapshot(Product? Product, bool Expanded);

    private static async Task<Product> ExtractDnsProduct(WebView2 view, Uri current, string productId, Func<bool> isCurrent)
    {
        async Task<DnsSnapshot?> Read(bool expand)
        {
            var json = await view.ExecuteScriptAsync(DnsSnapshotScript
                .Replace("__PRODUCT_ID__", JsonSerializer.Serialize(productId))
                .Replace("__EXPAND__", expand ? "true" : "false"));
            return JsonSerializer.Deserialize<DnsSnapshot>(json);
        }

        var snapshot = await Read(true);
        var product = snapshot?.Product ?? throw new InvalidOperationException(
            "Карточка DNS ещё не готова. Дождитесь появления названия, кода товара и цены, затем повторите извлечение.");
        if (snapshot!.Expanded)
        {
            for (var attempt = 0; attempt < 4 && isCurrent(); attempt++)
            {
                await Task.Delay(250);
                if (!isCurrent()) break;
                var updated = (await Read(false))?.Product;
                if (updated is not null && updated.Specifications.Length > product.Specifications.Length)
                    product.Specifications = updated.Specifications;
            }
        }
        product.Link = current.AbsoluteUri;
        product.Photos = Importers.ResolveProductPhotos(current, new[] { product.Photo }.Concat(product.Photos));
        product.Photo = product.Photos.FirstOrDefault() ?? "";
        return product;
    }

    private const string DnsSnapshotScript = """
        (() => {
            const parts = location.pathname.toLowerCase().split('/');
            const status = performance.getEntriesByType('navigation')[0]?.responseStatus || 0;
            if (!['dns-shop.ru', 'www.dns-shop.ru'].includes(location.hostname) ||
                parts[1] !== 'product' || parts[2] !== __PRODUCT_ID__ || status >= 400) return null;
            const q = s => document.querySelector(s);
            const text = n => (n?.textContent || '').replace(/\s+/g, ' ').trim();
            const title = q('h1.product-card-top__title');
            const card = title?.closest('.product-card');
            const buy = card?.querySelector('.product-card__buy-bottom .product-buy__price,.product-card-top .product-buy__price,.product-card__buy .product-buy__price');
            const price = (buy?.innerText || '').match(/^\s*(\d[\d\s]*(?:[.,]\d{1,2})?)\s*₽/);
            const code = text(q('.product-card-top__code')).match(/\b\d{6,}\b/);
            if (!text(title) || !price || !code) return null;
            const specs = new Map();
            let chars = 0;
            function collect(rows, names, values) {
                for (const row of document.querySelectorAll(rows)) {
                    const name = text(row.querySelector(names)).replace(/[:\s]+$/, '');
                    const value = text(row.querySelector(values));
                    const key = name.toLowerCase();
                    if (!name || !value || specs.has(key) || chars + name.length + value.length > 15000) continue;
                    specs.set(key, name + ': ' + value);
                    chars += name.length + value.length;
                }
            }
            collect('.product-characteristics__spec', '.product-characteristics__spec-title-content', '.product-characteristics__spec-value');
            collect('.product-card-top__specs-item', '.product-card-top__specs-item-title', '.product-card-top__specs-item-content');
            let photo = '';
            try {
                const raw = q('meta[property="og:image"]')?.content;
                const url = raw && new URL(raw, location.href);
                if (url && url.protocol === 'https:') photo = url.href;
            } catch {}
            const button = q('button.product-characteristics__expand');
            const gallery = card.querySelector('.product-card-top__gallery,.product-card-top__media,.product-images-slider');
            const photos = Array.from(gallery?.querySelectorAll('img') || [], img =>
                img.getAttribute('data-src') || img.currentSrc || img.getAttribute('src') || '');
            const expanded = __EXPAND__ && text(button) === 'Все характеристики';
            if (expanded) button.click();
            return { Expanded: expanded, Product: {
                Name: text(title), Article: code[0], Price: price[1].trim() + ' RUB', Photo: photo, Photos: photos,
                Description: text(q('.product-card-description__text-description')).slice(0, 3200),
                Specifications: Array.from(specs.values()).join('\n')
            }};
        })()
        """;
}
