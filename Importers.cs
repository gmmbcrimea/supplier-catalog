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
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ServiceUnavailableUntil = new();
    private static readonly TimeSpan AutomaticRetryLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PageRequestTimeout = TimeSpan.FromSeconds(10);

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

    public static async Task<Product> FromWeb(string input, CancellationToken cancellationToken = default,
        Action<string>? report = null, bool priceOnly = false)
    {
        Product? initial = null;
        var executableScript = false;
        try
        {
            initial = await FromWeb(Http, input, cancellationToken, report,
                html => executableScript = Regex.IsMatch(html,
                    """<script\b[^>]*\bsrc\s*=|<script(?:\s+type\s*=\s*['"](?:module|text/javascript)['"])?\s*>""",
                    RegexOptions.IgnoreCase));
        }
        catch (IncompleteProductPageException) when (executableScript) { }

        if (initial is not null && (!executableScript || !NeedsBrowserDetails(initial, priceOnly))) return initial;
        report?.Invoke(BrowserLoadingMessage);
        try
        {
            return await FromBrowser(WebUri(input)!, input, initial, priceOnly, cancellationToken);
        }
        catch (BrowserNodeMissingException) when (initial is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missing = string.IsNullOrWhiteSpace(initial.Price)
                ? (priceOnly || !string.IsNullOrWhiteSpace(initial.Specifications)
                    ? "цена" : "цена и характеристики")
                : "характеристики";
            initial.ImportNotice = $"Карточка загружена. Не удалось получить: {missing}. " +
                "Карточку можно сохранить или попробовать извлечь недостающие данные через кнопку с глобусом.";
            return initial;
        }
        catch (BrowserProductException ex) when (initial is not null)
        {
            initial.ImportNotice = ex.Message;
            return initial;
        }
    }

    private const string IncompleteProductPageMessage =
        "Сайт вернул промежуточную страницу. Откройте товар через глобус и дождитесь загрузки карточки.";
    private sealed class IncompleteProductPageException() : InvalidOperationException(IncompleteProductPageMessage);

    internal static async Task<Product> FromWeb(HttpClient client, string input, CancellationToken cancellationToken,
        Action<string>? report = null, Action<string>? inspectHtml = null)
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

            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(PageRequestTimeout);
            try
            {
                using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                    return await ReadProduct(response, address, input, requestTimeout.Token, inspectHtml);

                var now = DateTimeOffset.UtcNow;
                var retryAfter = response.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - now : TimeSpan.FromSeconds(5));
                until = now + (delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay);
                until = ServiceUnavailableUntil.AddOrUpdate(host, until, (_, previous) => previous > until ? previous : until);
                if (!retry) throw ServiceUnavailable(until);
            }
            catch (OperationCanceledException ex) when (requestTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Не удалось загрузить страницу за {PageRequestTimeout.TotalSeconds:0} секунд.", ex);
            }
        }
    }

    private static InvalidOperationException ServiceUnavailable(DateTimeOffset until)
    {
        var seconds = Math.Max(1, Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds));
        return new($"Сайт временно недоступен (HTTP 503). Через {seconds:0} сек. вставьте ссылку снова или заполните карточку вручную.");
    }

    private static async Task<Product> ReadProduct(HttpResponseMessage response, Uri address, string input,
        CancellationToken cancellationToken, Action<string>? inspectHtml)
    {
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"Сайт отказал в прямой загрузке (HTTP {(int)response.StatusCode}). Откройте страницу через глобус и извлеките данные, если сайт предоставит доступ.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Сайт вернул HTTP {(int)response.StatusCode}. Можно заполнить карточку вручную.");
        if (response.Content.Headers.ContentLength > 12_000_000)
            throw new InvalidOperationException("Страница слишком большая. Попробуйте открыть её в браузере.");
        await response.Content.LoadIntoBufferAsync(12_000_000).WaitAsync(cancellationToken);
        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        inspectHtml?.Invoke(html);
        return ParseHtml(html, response.RequestMessage?.RequestUri ?? address, input);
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

        var heading = doc.DocumentNode.Descendants("h1").FirstOrDefault(node =>
            !node.Ancestors().Any(parent => parent.Name is "header" or "nav" or "footer"));
        Product? product = null;
        var productMarkup = false;
        var manufacturerPartNumber = "";
        var unavailableWithoutPrice = false;
        foreach (var script in doc.DocumentNode.Descendants("script").Where(n =>
            n.GetAttributeValue("type", "").Equals("application/ld+json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var data = JsonDocument.Parse(script.InnerText);
                foreach (var entry in Walk(data.RootElement))
                {
                    if (!IsProduct(entry)) continue;
                    var name = Clean(Value(Get(entry, "name")));
                    var declared = Value(Get(entry, "url"));
                    if (declared.Length > 0 && Uri.TryCreate(address, declared, out var itemUrl) &&
                        (!itemUrl.IdnHost.Equals(address.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                         itemUrl.AbsolutePath.TrimEnd('/') != address.AbsolutePath.TrimEnd('/'))) continue;
                    if (declared.Length == 0 && heading is not null &&
                        !name.Equals(Clean(heading.InnerText), StringComparison.OrdinalIgnoreCase)) continue;
                    productMarkup = true;
                    var offer = Get(entry, "offers");
                    if (offer.ValueKind == JsonValueKind.Array) offer = offer.EnumerateArray().FirstOrDefault();
                    var price = First(Value(Get(offer, "price")), Value(Get(offer, "lowPrice")));
                    var currency = Value(Get(offer, "priceCurrency"));
                    unavailableWithoutPrice = Value(Get(offer, "availability")).EndsWith("OutOfStock",
                        StringComparison.OrdinalIgnoreCase) && IsZeroPrice(price);
                    if (unavailableWithoutPrice) price = "";
                    product = new Product
                    {
                        Name = Clean(Value(Get(entry, "name"))),
                        Article = Clean(Value(Get(entry, "sku"))),
                        Description = Clean(Value(Get(entry, "description"))),
                        Specifications = string.Join("\n", new[]
                        {
                            StructuredSpecifications(Get(entry, "additionalProperty")),
                            Specification("Цвет", Value(Get(entry, "color")), ""),
                            Specification("Материал", Value(Get(entry, "material")), ""),
                            Specification("Размер", Value(Get(entry, "size")), "")
                        }.Where(spec => spec.Length > 0)),
                        Price = (price + " " + (price.Length > 0 ? currency : "")).Trim(),
                        Photo = ImageValue(Get(entry, "image")),
                        Photos = ImageValues(Get(entry, "image")).ToArray()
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
        product.Name = First(product.Name, Clean(heading?.InnerText ?? ""), Meta("name"),
            Meta("og:title", "twitter:title"),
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
        var siteSpecifications = SiteSpecifications(doc, address, product).ToArray();
        var visibleSpecifications = siteSpecifications.Any(value => value.Length > 0)
            ? siteSpecifications : VisibleSpecifications(doc);
        product.Specifications = string.Join("\n", product.Specifications.Split('\n').Concat(microdata).Concat(parameters)
            .Concat(visibleSpecifications).Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        var articleProperty = doc.DocumentNode.SelectSingleNode("//*[@itemprop='sku' and not(self::meta)]");
        product.Article = First(product.Article, Meta("sku"), Clean(articleProperty?.InnerText ?? ""),
            ArticleFromSpecifications(product.Specifications), manufacturerPartNumber, Meta("mpn"));
        var priceText = Meta("product:price:amount", "og:price:amount", "price");
        if (priceText.Length > 0 && !(unavailableWithoutPrice && IsZeroPrice(priceText)))
            product.Price = First(product.Price, (priceText + " " + Meta("product:price:currency", "og:price:currency", "priceCurrency")).Trim());
        var scope = heading?.Ancestors().FirstOrDefault(node =>
            node.GetAttributeValue("itemtype", "").TrimEnd('/').EndsWith("schema.org/Product", StringComparison.OrdinalIgnoreCase) ||
            node.GetClasses().Any(name => name is "product-card" or "product-detail" or "product-page" or "card-page"));
        var gallery = scope?.Descendants().FirstOrDefault(node =>
            node.GetClasses().Any(name => name is "product-gallery" or "product-card__gallery" or
                "product-card-top__gallery" or "product-detail__gallery") &&
            !node.Ancestors().TakeWhile(parent => parent != scope).Any(parent =>
                parent.GetClasses().Any(name => name.Contains("related", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("similar", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("recommend", StringComparison.OrdinalIgnoreCase))));
        if (IsSite(address, "detmir.ru"))
            gallery ??= doc.DocumentNode.SelectSingleNode("//*[@data-testid='dti-product-gallery']");
        var imageNode = gallery?.SelectSingleNode(".//img") ?? scope?.SelectSingleNode(".//img[@itemprop='image']") ??
            (IsSite(address, "pollet.ru") ? doc.DocumentNode.SelectSingleNode("//img[@id='mainImage']") : null);
        ApplyStoreFields(doc, address, product, ref imageNode);
        var photo = First(product.Photo, Meta("og:image", "twitter:image", "image"),
            imageNode?.GetAttributeValue("data-src", "") ?? "", imageNode?.GetAttributeValue("src", "") ?? "");
        var galleryPhotos = gallery?.Descendants("img").Select(node => First(
            node.GetAttributeValue("data-full", ""), node.GetAttributeValue("data-src", ""), node.GetAttributeValue("src", ""))) ?? [];
        if (IsSite(address, "alensio.ru"))
        {
            var alensioPhotos = AlensioPhotos(doc).ToArray();
            if (alensioPhotos.Length > 0)
            {
                photo = alensioPhotos[0];
                galleryPhotos = alensioPhotos;
                product.Photos = [];
            }
        }
        if (IsSite(address, "pollet.ru") && doc.GetElementbyId("lightSlider") is { } slider)
            galleryPhotos = galleryPhotos.Concat(slider.SelectNodes(".//li/a[@href]")?
                .Select(link => link.GetAttributeValue("href", "")) ?? []);
        product.Photos = ResolveProductPhotos(address, new[] { photo }.Concat(product.Photos).Concat(galleryPhotos));
        product.Photo = product.Photos.FirstOrDefault() ?? "";
        var hasProductDetails = productMarkup || Meta("og:type").StartsWith("product", StringComparison.OrdinalIgnoreCase) ||
            doc.DocumentNode.SelectSingleNode("//*[@itemscope and contains(@itemtype,'schema.org/Product')]") is not null ||
            product.Specifications.Length > 0 || product.Article.Length > 0 || product.Price.Length > 0;
        var siteName = Meta("og:site_name");
        if (Matches(product.Name, @"^(?:загрузка|loading|just a moment|access denied|доступ запрещ[её]н)[.\s…!]*$") ||
            (IsSite(address, "letu.ru") && Matches(product.Name, @"^(?:л[’'\s-]*[эе]туаль|l[’'\s-]*[eé]toile)$")) ||
            (!hasProductDetails && (heading is null || product.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))))
            throw new IncompleteProductPageException();
        return product;
    }

    internal static string[] ResolveProductPhotos(Uri address, IEnumerable<string> sources) => sources
        .Where(source => !string.IsNullOrWhiteSpace(source))
        .Select(source => Uri.TryCreate(address, HtmlEntity.DeEntitize(source.Trim()), out var uri)
            ? WebUri(uri.AbsoluteUri)?.AbsoluteUri : null)
        .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> AlensioPhotos(HtmlDocument document)
    {
        var slider = document.DocumentNode.SelectSingleNode(
            "//div[contains(concat(' ',normalize-space(@class),' '),' product-info ')]" +
            "//div[contains(concat(' ',normalize-space(@class),' '),' bx_item_slider ')]");
        if (slider is null) yield break;
        foreach (var image in slider.Descendants("img").Where(node => node.GetClasses().Contains("res-img")))
        {
            var source = First(image.GetAttributeValue("fullsize", ""), image.GetAttributeValue("src", ""));
            var parts = source.Split('/');
            if (parts.Length == 7 && parts[1] == "upload" && parts[2] == "resize_cache" &&
                parts[5] == "228_228_1")
                source = $"/upload/{parts[3]}/{parts[4]}/{parts[6]}";
            if (source.Length > 0) yield return source;
        }
        var thumbnails = slider.SelectNodes(
            ".//div[contains(concat(' ',normalize-space(@class),' '),' bx_slider_conteiner ')]" +
            "//*[@rel='product_fancy_link' and @href]");
        if (thumbnails is null) yield break;
        foreach (var thumbnail in thumbnails)
            yield return thumbnail.GetAttributeValue("href", "");
    }

    private static IEnumerable<string> ImageValues(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().SelectMany(ImageValues)
            : [ImageValue(element)];

    private static IEnumerable<string> SiteSpecifications(HtmlDocument doc, Uri address, Product product)
    {
        if (IsSite(address, "garmin.com"))
            return GarminSpecifications(doc, product);
        if (IsSite(address, "mosigra.ru") || IsSite(address, "hobbygames.ru"))
            return BoardGameSpecifications(doc);
        if (IsSite(address, "trial-sport.ru"))
        {
            var rows = doc.DocumentNode.SelectNodes("//*[contains(@class,'InfoTabs_table__')]/*");
            return rows?.Select(row =>
            {
                var (name, value) = ReadParameter(row);
                return Specification(name, value, "");
            }) ?? [];
        }
        if (IsSite(address, "eapteka.ru"))
        {
            var section = doc.DocumentNode.SelectSingleNode("//*[@data-action='article']/ancestor::div[p][1]");
            return section?.SelectNodes("./p")?.Select(row =>
            {
                var text = Clean(row.InnerText);
                var colon = text.IndexOf(':');
                return colon > 0 && Matches(text[..colon], @"^(?:производитель|действующее вещество|срок годности)$")
                    ? Specification(text[..colon], text[(colon + 1)..], "") : "";
            }) ?? [];
        }
        if (IsSite(address, "bethowen.ru"))
        {
            var values = doc.DocumentNode.SelectNodes(
                "//*[contains(concat(' ',normalize-space(@class),' '),' props-link ')]");
            return values?.Select(value =>
            {
                var name = Clean(value.ParentNode.SelectSingleNode(".//*[@itemprop='name']")?.InnerText ?? "");
                return name == "Бренд привязка" ? "" : Specification(name, value.InnerText, "");
            }) ?? [];
        }
        if (IsSite(address, "komtek.net.ru"))
        {
            const string label = "./*[contains(concat(' ',normalize-space(@class),' '),' ty-product-feature__label ')]";
            var stockRows = doc.DocumentNode.SelectNodes(
                "//*[contains(concat(' ',normalize-space(@class),' '),' ty-product-feature__stock ')]")?.ToArray() ?? [];
            var stockLabels = stockRows.Select(row => Clean(row.SelectSingleNode(label)?.InnerText ?? "").TrimEnd(':'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rows = doc.GetElementbyId("content_features")?.SelectNodes(
                ".//*[contains(concat(' ',normalize-space(@class),' '),' ty-product-feature ')]");
            var features = rows?.Select(row =>
            {
                var name = Clean(row.SelectSingleNode(label)?.InnerText ?? "").TrimEnd(':');
                var value = row.SelectSingleNode(
                    "./*[contains(concat(' ',normalize-space(@class),' '),' ty-product-feature__value ')]");
                return stockLabels.Contains(name) ? "" : Specification(name, value?.InnerText ?? "", "");
            }) ?? [];
            var warranty = stockRows.Where(row =>
                Clean(row.SelectSingleNode(label)?.InnerText ?? "").TrimEnd(':')
                    .Equals("Срок гарантии", StringComparison.OrdinalIgnoreCase))
                .Select(row => Specification("Срок гарантии",
                    row.SelectSingleNode(label + "/following-sibling::*[1]")?.InnerText ?? "", ""));
            return features.Concat(warranty);
        }
        if (IsSite(address, "safe.ru"))
        {
            var rows = doc.DocumentNode.SelectNodes(
                "//*[contains(concat(' ',normalize-space(@class),' '),' card__characteristics ')]//table//tr");
            return rows?.Select(row =>
            {
                var cells = row.SelectNodes("./th | ./td");
                return cells is { Count: 2 } ? Specification(cells[0].InnerText, cells[1].InnerText, "") : "";
            }) ?? [];
        }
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
