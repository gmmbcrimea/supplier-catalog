using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace SupplierCatalog;

internal static partial class Importers
{
    internal const string BrowserLoadingMessage = "Загружаю страницу в Microsoft Edge…";
    private static readonly SemaphoreSlim BrowserSlot = new(1, 1);
    private static readonly Regex SpecificationsControlName = new(SpecificationHeading, RegexOptions.IgnoreCase);
    private sealed class BrowserProductException(string message) : InvalidOperationException(message);
    private sealed class BrowserNodeMissingException() : InvalidOperationException(BrowserDependencyMessage);
    internal const string BrowserDependencyMessage =
        "Для автоматического импорта через Edge нужен Node.js x64 версии 20 или новее. " +
        "Установите его с https://nodejs.org/download или воспользуйтесь кнопкой с глобусом.";

    private static bool NeedsBrowserDetails(Product product, bool priceOnly) =>
        string.IsNullOrWhiteSpace(product.Price) ||
        (!priceOnly && string.IsNullOrWhiteSpace(product.Specifications));

    private static async Task<Product> FromBrowser(Uri address, string original, Product? initial, bool priceOnly,
        CancellationToken cancellationToken)
    {
        await BrowserSlot.WaitAsync(cancellationToken);
        Product? best = initial;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            ConfigurePlaywrightNode();
            using var playwright = await Playwright.CreateAsync();
            token.ThrowIfCancellationRequested();
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Channel = "msedge", Headless = true, Timeout = 8000
            });
            token.ThrowIfCancellationRequested();
            await using var context = await browser.NewContextAsync(new() { AcceptDownloads = false });
            var page = await context.NewPageAsync();
            var response = await page.GotoAsync(address.AbsoluteUri, new()
            {
                WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 9000
            }).WaitAsync(token);
            if (response is { Status: >= 400 })
                throw new BrowserProductException($"Сайт вернул HTTP {response.Status} в браузере. Попробуйте открыть товар через глобус.");

            var tabAttempted = false;
            string? lastHtml = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var html = await page.ContentAsync().WaitAsync(token);
                if (html.Length > 12_000_000)
                    throw new BrowserProductException("Страница в браузере слишком большая. Попробуйте открыть товар через глобус.");
                if (html != lastHtml && WebUri(page.Url) is { } current)
                {
                    lastHtml = html;
                    try
                    {
                        var rendered = ParseHtml(html, current, original);
                        best = best is null ? rendered : FillFromBrowser(best, rendered);
                        if (!NeedsBrowserDetails(best, priceOnly)) return best;
                    }
                    catch (IncompleteProductPageException) { }
                }

                if (!priceOnly && !tabAttempted && best is { Specifications.Length: 0 })
                {
                    tabAttempted = await OpenSpecifications(page, token);
                }
                await Task.Delay(700, token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return best ?? throw new BrowserProductException(
                "Карточка не успела загрузиться в Microsoft Edge. Попробуйте открыть товар через глобус.");
        }
        catch (PlaywrightException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (best is not null) return best;
            var missingEdge = ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase);
            throw new BrowserProductException(missingEdge
                ? "Microsoft Edge не найден. Установите Edge с https://www.microsoft.com/edge/download или откройте товар через глобус."
                : "Microsoft Edge не смог загрузить карточку. Попробуйте открыть товар через глобус.");
        }
        finally { BrowserSlot.Release(); }
    }

    private static void ConfigurePlaywrightNode()
    {
        const string variable = "PLAYWRIGHT_NODEJS_PATH";
        var path = Environment.GetEnvironmentVariable(variable) ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || FileVersionInfo.GetVersionInfo(path).FileMajorPart < 20)
            throw new BrowserNodeMissingException();
        Environment.SetEnvironmentVariable(variable, path);
    }

    private static async Task<bool> OpenSpecifications(IPage page, CancellationToken token)
    {
        var control = page.GetByRole(AriaRole.Tab, new() { NameRegex = SpecificationsControlName }).First;
        if (!await control.IsVisibleAsync().WaitAsync(token))
        {
            control = page.GetByRole(AriaRole.Button, new() { NameRegex = SpecificationsControlName }).First;
            if (!await control.IsVisibleAsync().WaitAsync(token)) return false;
        }
        try
        {
            var selected = await control.GetAttributeAsync("aria-selected", new() { Timeout = 1000 }).WaitAsync(token);
            var expanded = await control.GetAttributeAsync("aria-expanded", new() { Timeout = 1000 }).WaitAsync(token);
            if (selected != "true" && expanded != "true")
                await control.ClickAsync(new() { Timeout = 1000 }).WaitAsync(token);
        }
        catch (PlaywrightException) { }
        return true;
    }

    private static Product FillFromBrowser(Product initial, Product rendered)
    {
        var sameArticle = initial.Article.Length > 0 && rendered.Article.Length > 0 &&
            initial.Article.Equals(rendered.Article, StringComparison.OrdinalIgnoreCase);
        if (!sameArticle && ((initial.Article.Length > 0 && rendered.Article.Length > 0) ||
            (!initial.Name.Contains(rendered.Name, StringComparison.OrdinalIgnoreCase) &&
             !rendered.Name.Contains(initial.Name, StringComparison.OrdinalIgnoreCase))))
            return initial;

        var result = initial.Copy();
        result.Article = First(initial.Article, rendered.Article);
        result.Description = First(initial.Description, rendered.Description);
        result.Specifications = First(initial.Specifications, rendered.Specifications);
        result.Price = First(initial.Price, rendered.Price);
        result.Photo = First(initial.Photo, rendered.Photo);
        result.Photos = initial.Photos.Concat(rendered.Photos).Distinct(StringComparer.Ordinal).ToArray();
        return result;
    }
}
