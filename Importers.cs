using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace SupplierCatalog;

internal static partial class Importers
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ServiceUnavailableUntil = new();
    private static readonly TimeSpan AutomaticRetryLimit = TimeSpan.FromSeconds(8);

    static Importers()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("SupplierCatalog/1.0");
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    public static Uri? WebUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https") &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;

    internal static async Task<byte[]?> DownloadPhoto(Uri uri)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 10_000_000) return null;
            using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var result = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await source.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (result.Length + count > 10_000_000) return null;
                result.Write(buffer, 0, count);
            }
            return ExcelPhoto(result.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }

    internal static byte[]? ExcelPhoto(byte[] bytes)
    {
        var image = bytes.AsSpan();
        if (image.Length < 12 || !image[..4].SequenceEqual("RIFF"u8) || !image[8..12].SequenceEqual("WEBP"u8))
            return bytes;

        using var data = SkiaSharp.SKData.CreateCopy(bytes);
        using var codec = SkiaSharp.SKCodec.Create(data);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 24_000_000) return null;
        using var bitmap = SkiaSharp.SKBitmap.Decode(codec);
        using var png = bitmap?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }

    public static Task<Product> FromWeb(string input, CancellationToken cancellationToken = default,
        Action<string>? report = null) => FromWeb(Http, input, cancellationToken, report);

    internal static async Task<Product> FromWeb(HttpClient client, string input, CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        var address = WebUri(input) ?? throw new ArgumentException("Введите полный адрес товара, начинающийся с https:// или http://.");
        var host = address.IdnHost;
        var retry = true;
        while (true)
        {
            if (ServiceUnavailableUntil.TryGetValue(host, out var until))
            {
                var remaining = until - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    if (!retry || remaining > AutomaticRetryLimit) throw ServiceUnavailable(until);
                    report?.Invoke($"Сайт временно недоступен (HTTP 503). Повторяю через {Math.Ceiling(remaining.TotalSeconds):0} сек…");
                    await Task.Delay(remaining, cancellationToken);
                    retry = false;
                    continue;
                }
                ServiceUnavailableUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(host, until));
                continue;
            }

            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                return await ReadProduct(response, address, input, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - now : TimeSpan.FromSeconds(5));
            until = now + (delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay);
            until = ServiceUnavailableUntil.AddOrUpdate(host, until, (_, previous) => previous > until ? previous : until);
            if (!retry) throw ServiceUnavailable(until);
        }
    }

    private static InvalidOperationException ServiceUnavailable(DateTimeOffset until)
    {
        var seconds = Math.Max(1, Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds));
        return new($"Сайт временно недоступен (HTTP 503). Через {seconds:0} сек. вставьте ссылку снова или заполните карточку вручную.");
    }

    private static async Task<Product> ReadProduct(HttpResponseMessage response, Uri address, string input,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"Сайт отказал в прямой загрузке (HTTP {(int)response.StatusCode}). Откройте страницу через глобус и извлеките данные, если сайт предоставит доступ.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Сайт вернул HTTP {(int)response.StatusCode}. Можно заполнить карточку вручную.");
        if (response.Content.Headers.ContentLength > 12_000_000)
            throw new InvalidOperationException("Страница слишком большая. Попробуйте открыть её в браузере.");
        await response.Content.LoadIntoBufferAsync(12_000_000).WaitAsync(TimeSpan.FromSeconds(25), cancellationToken);
        return ParseHtml(await response.Content.ReadAsStringAsync(cancellationToken), response.RequestMessage?.RequestUri ?? address, input);
    }

    internal static Product ParseHtml(string html, Uri address, string original)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        string Meta(params string[] keys)
        {
            foreach (var key in keys)
            foreach (var node in doc.DocumentNode.Descendants("meta"))
            {
                if (!new[] { "property", "name", "itemprop" }.Any(a =>
                    node.GetAttributeValue(a, "").Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
                var content = node.GetAttributeValue("content", "");
                if (!string.IsNullOrWhiteSpace(content)) return Clean(content);
            }
            return "";
        }

        Product? product = null;
        var manufacturerPartNumber = "";
        foreach (var script in doc.DocumentNode.Descendants("script").Where(n =>
            n.GetAttributeValue("type", "").Equals("application/ld+json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var data = JsonDocument.Parse(script.InnerText);
                foreach (var entry in Walk(data.RootElement))
                {
                    if (!IsProduct(entry)) continue;
                    var offer = Get(entry, "offers");
                    if (offer.ValueKind == JsonValueKind.Array) offer = offer.EnumerateArray().FirstOrDefault();
                    var price = First(Value(Get(offer, "price")), Value(Get(offer, "lowPrice")));
                    var currency = Value(Get(offer, "priceCurrency"));
                    product = new Product
                    {
                        Name = Clean(Value(Get(entry, "name"))),
                        Article = Clean(Value(Get(entry, "sku"))),
                        Description = Clean(Value(Get(entry, "description"))),
                        Specifications = StructuredSpecifications(Get(entry, "additionalProperty")),
                        Price = (price + " " + (price.Length > 0 ? currency : "")).Trim(),
                        Photo = ImageValue(Get(entry, "image"))
                    };
                    manufacturerPartNumber = Clean(Value(Get(entry, "mpn")));
                    break;
                }
            }
            catch (JsonException) { }
            if (product is not null) break;
        }

        product ??= new Product();
        product.Link = original;
        product.Name = First(product.Name, Meta("og:title", "twitter:title"),
            Clean(doc.DocumentNode.SelectSingleNode("//h1")?.InnerText ?? ""),
            Clean(doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? ""));
        var visibleDescription = doc.DocumentNode.SelectNodes("//*[@itemprop='description' and not(self::meta)]")?
            .Select(node => Clean(node.InnerText)).FirstOrDefault(value => value.Length > 0) ?? "";
        var productTab = doc.DocumentNode.SelectSingleNode(
            "//*[contains(concat(' ',normalize-space(@class),' '),' card-page-tab-content ')][@data-tab='1']");
        var catalogDescription = productTab?.SelectSingleNode(
            ".//*[contains(concat(' ',normalize-space(@class),' '),' product-content ')]");
        var descriptions = new[] { ReadParagraphs(catalogDescription), product.Description, visibleDescription,
            Meta("description", "og:description", "twitter:description") };
        product.Description = First(descriptions.FirstOrDefault(value => value.Length > 0 &&
            !value.Equals(product.Name, StringComparison.OrdinalIgnoreCase)) ?? "", First(descriptions));
        var properties = doc.DocumentNode.SelectNodes("//*[@itemprop='additionalProperty']");
        var microdata = properties?.Select(node => Specification(
            PropertyText(node, "name"), PropertyText(node, "value"), PropertyText(node, "unitText"))) ?? [];
        var parameterRows = productTab?.SelectNodes(
            ".//*[contains(concat(' ',normalize-space(@class),' '),' card-page-params-row ')]");
        var parameters = parameterRows?.Select(row =>
        {
            var cells = row.SelectNodes("./div");
            return cells is { Count: 2 } ? Specification(cells[0].InnerText.Trim().TrimEnd('?'), cells[1].InnerText, "") : "";
        }) ?? [];
        product.Specifications = string.Join("\n", product.Specifications.Split('\n').Concat(microdata).Concat(parameters)
            .Concat(SiteSpecifications(doc, address, product))
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        var articleProperty = doc.DocumentNode.SelectSingleNode("//*[@itemprop='sku' and not(self::meta)]");
        product.Article = First(product.Article, Meta("sku"), Clean(articleProperty?.InnerText ?? ""),
            ArticleFromSpecifications(product.Specifications), manufacturerPartNumber, Meta("mpn"));
        var priceText = Meta("product:price:amount", "og:price:amount", "price");
        if (priceText.Length > 0)
            product.Price = First(product.Price, (priceText + " " + Meta("product:price:currency", "og:price:currency", "priceCurrency")).Trim());
        var imageNode = doc.DocumentNode.SelectSingleNode("//img[@itemprop='image']") ??
            (IsSite(address, "pollet.ru") ? doc.DocumentNode.SelectSingleNode("//img[@id='mainImage']") : null);
        var photo = First(product.Photo, Meta("og:image", "twitter:image", "image"),
            imageNode?.GetAttributeValue("data-src", "") ?? "", imageNode?.GetAttributeValue("src", "") ?? "");
        product.Photo = photo.Length > 0 && Uri.TryCreate(address, HtmlEntity.DeEntitize(photo), out var resolved)
            ? WebUri(resolved.AbsoluteUri)?.AbsoluteUri ?? "" : "";
        return product;
    }

    private static IEnumerable<string> SiteSpecifications(HtmlDocument doc, Uri address, Product product)
    {
        if (IsSite(address, "pollet.ru"))
        {
            var rows = doc.DocumentNode.SelectNodes("//*[contains(concat(' ',normalize-space(@class),' '),' info__list ')]" +
                "/*[contains(concat(' ',normalize-space(@class),' '),' info__item ')]");
            return rows?.Select(row =>
            {
                var cells = row.SelectNodes("./span");
                return cells is { Count: >= 2 } ? Specification(cells[0].InnerText, cells[1].InnerText, "") : "";
            }) ?? [];
        }
        if (IsSite(address, "alensio.ru") && doc.GetElementbyId("tab-description") is { } node)
        {
            var description = node.CloneNode(true);
            var result = new List<string>();
            foreach (var item in description.SelectNodes(".//li | .//text()")?.ToArray() ?? [])
            {
                var value = Clean(item.InnerText);
                var colon = value.IndexOf(':');
                if (colon < 1 || (item.Name != "li" && !Regex.IsMatch(value, @"^(Габариты коробки|Вес)\s*:", RegexOptions.IgnoreCase)))
                    continue;
                var spec = Specification(value[..colon], value[(colon + 1)..], "");
                if (spec.Length == 0) continue;
                result.Add(spec);
                item.Remove();
            }
            if (result.Count > 0) product.Description = Clean(description.InnerText);
            return result;
        }
        if (IsSite(address, "monofix.shop") && doc.GetElementbyId("requestContext") is { } state)
        {
            try
            {
                using var data = JsonDocument.Parse(state.InnerText);
                var variant = Get(Get(Get(Get(data.RootElement, "pageModel"), "context"), "productCard"), "mainVariant");
                var characteristics = Get(variant, "characteristics");
                if (characteristics.ValueKind == JsonValueKind.Array)
                    return characteristics.EnumerateArray().Select(item => Specification(
                        Value(Get(item, "title")), Value(Get(item, "value")), "")).ToArray();
            }
            catch (JsonException) { }
        }
        return [];
    }

    private static bool IsSite(Uri address, string host) =>
        address.Host.Equals(host, StringComparison.OrdinalIgnoreCase) ||
        address.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);

    private static string ReadParagraphs(HtmlNode? node)
    {
        if (node is null) return "";
        var lines = Regex.Split(node.InnerHtml, @"<br\s*/?>", RegexOptions.IgnoreCase)
            .Select(Clean).Where(line => line.Length > 0);
        return string.Join("\n", lines);
    }

    private static IEnumerable<JsonElement> Walk(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            yield return element;
            foreach (var field in element.EnumerateObject())
            foreach (var child in Walk(field.Value)) yield return child;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
            foreach (var child in Walk(item)) yield return child;
    }

    private static bool IsProduct(JsonElement element)
    {
        var type = Get(element, "@type");
        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => ProductType(Value(t))) : ProductType(Value(type));
    }

    private static bool ProductType(string type) => type.Equals("Product", StringComparison.OrdinalIgnoreCase) ||
        type.EndsWith("/Product", StringComparison.OrdinalIgnoreCase);

    private static JsonElement Get(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string Value(JsonElement element) => element.ValueKind is JsonValueKind.String or JsonValueKind.Number
        ? element.ToString() : "";

    private static string StructuredSpecifications(JsonElement properties)
    {
        IEnumerable<JsonElement> items = properties.ValueKind == JsonValueKind.Array
            ? properties.EnumerateArray().ToArray() : [properties];
        return string.Join("\n", items.Select(item => Specification(
            Value(Get(item, "name")), Value(Get(item, "value")), Value(Get(item, "unitText"))))
            .Where(value => value.Length > 0));
    }

    private static string PropertyText(HtmlNode node, string key)
    {
        var property = node.SelectSingleNode($".//*[@itemprop='{key}']");
        return property?.GetAttributeValue("content", property.InnerText) ?? "";
    }

    private static string Specification(string name, string value, string unit)
    {
        name = Clean(name).TrimEnd(':');
        value = Clean(value);
        unit = Clean(unit);
        if (name.Length == 0 || value.Length == 0) return "";
        return unit.Length == 0 ? $"{name}: {value}" : $"{name}: {value} {unit}";
    }

    internal static string ArticleFromSpecifications(string specifications)
    {
        var match = Regex.Match(specifications, @"^[^\S\r\n]*(?:артикул|sku|article)[^\S\r\n]*[:：][^\S\r\n]*([^\r\n]+)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static string ImageValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => First(element.EnumerateArray().Select(ImageValue).ToArray()),
        JsonValueKind.Object => First(Value(Get(element, "url")), Value(Get(element, "contentUrl"))),
        _ => Value(element)
    };

    private static string First(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static string Clean(string text)
    {
        var decoded = HtmlEntity.DeEntitize(text);
        if (decoded.Contains('<'))
        {
            var fragment = new HtmlDocument();
            fragment.LoadHtml(decoded);
            decoded = fragment.DocumentNode.InnerText;
        }
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}
