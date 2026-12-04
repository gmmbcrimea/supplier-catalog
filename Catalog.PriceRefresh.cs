using ClosedXML.Excel;

namespace SupplierCatalog;

internal sealed record PriceRefreshFailure(string Sheet, int Row, string Product, string Reason);
internal sealed record PriceRefreshResult(int Total, int Updated, IReadOnlyList<PriceRefreshFailure> Failures);

internal sealed partial class Catalog
{
    private sealed record PriceRow(string Sheet, int Row, string Name, string Article, string Link,
        XLCellValue Price, string Currency, bool HasFormula)
    {
        public PriceRefreshFailure Failed(string reason) => new(Sheet, Row, Name, reason);
    }

    private sealed record PriceLookup(string Text, string Error);

    public Task<PriceRefreshResult> RefreshPrices(IProgress<(int Done, int Total)> progress, CancellationToken token) =>
        RefreshPrices((link, cancellation) => Importers.FromWeb(link, cancellation, priceOnly: true), progress, token);

    internal async Task<PriceRefreshResult> RefreshPrices(Func<string, CancellationToken, Task<Product>> lookup,
        IProgress<(int Done, int Total)>? progress, CancellationToken token)
    {
        var rows = await Task.Run(() => WithWriteLock(() =>
        {
            using var book = Load();
            return ReadPriceRows(book).ToArray();
        }), token);
        var cache = new Dictionary<Uri, PriceLookup>();
        var changes = new List<(PriceRow Row, decimal Value)>();
        var failures = new List<PriceRefreshFailure>();
        progress?.Report((0, rows.Length));
        for (var i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            if (row.HasFormula) failures.Add(row.Failed("Цена рассчитывается формулой."));
            else if (Importers.WebUri(row.Link) is not { } address)
                failures.Add(row.Failed("Некорректная ссылка на товар."));
            else
            {
                if (!cache.TryGetValue(address, out var result))
                {
                    try { result = new((await lookup(row.Link, token)).Price, ""); }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        result = new("", ex.Message);
                    }
                    cache.Add(address, result);
                }
                if (result.Error.Length > 0) failures.Add(row.Failed(result.Error));
                else if (string.IsNullOrWhiteSpace(result.Text))
                {
                    if (!string.IsNullOrWhiteSpace(row.Price.ToString())) failures.Add(row.Failed("На сайте не найдена цена."));
                }
                else if (!TryParsePrice(result.Text, out var value, out var currency) || value < 0)
                    failures.Add(row.Failed("На сайте указана цена в неподдерживаемом формате."));
                else if (row.Currency.Length > 0 && currency.Length > 0 &&
                    NormalizeCurrency(row.Currency) != NormalizeCurrency(currency))
                    failures.Add(row.Failed($"Валюта на сайте изменилась ({row.Currency} → {currency})."));
                else if (!row.Price.IsNumber || row.Price.GetNumber() != (double)value)
                    changes.Add((row, value));
            }
            progress?.Report((i + 1, rows.Length));
        }
        if (changes.Count == 0) return new(rows.Length, 0, failures);

        var updated = 0;
        try
        {
            updated = await Task.Run(() => WithWriteLock(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!HasWorkbook) throw new IOException("Книга Excel недоступна.");
                using var book = Load();
                var current = ReadPriceRows(book).ToDictionary(row => (row.Sheet, row.Row));
                var count = 0;
                foreach (var (row, value) in changes)
                {
                    if (!current.TryGetValue((row.Sheet, row.Row), out var entry) || entry != row)
                        continue;
                    var sheet = book.Worksheet(row.Sheet);
                    sheet.Cell(row.Row, FindColumn(sheet, "Цена")!.Value).Value = value;
                    count++;
                }
                if (count > 0) Save(book);
                foreach (var (row, _) in changes)
                    if (!current.TryGetValue((row.Sheet, row.Row), out var entry) || entry != row)
                        failures.Add(row.Failed("Строка изменилась во время проверки."));
                return count;
            }), token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.AddRange(changes.Select(change => change.Row.Failed(ex.Message)));
        }
        return new(rows.Length, updated, failures);
    }

    private static IEnumerable<PriceRow> ReadPriceRows(XLWorkbook book)
    {
        foreach (var sheet in book.Worksheets.Where(IsCatalogSheet))
        {
            if (FindColumn(sheet, ProductLinkHeader) is not { } linkColumn ||
                FindColumn(sheet, "Цена") is not { } priceColumn) continue;
            var currency = FindColumn(sheet, "Валюта");
            var article = FindColumn(sheet, ArticleHeader);
            foreach (var linkCell in sheet.Column(linkColumn).CellsUsed().Where(cell => cell.Address.RowNumber > 1))
            {
                var link = linkCell.HasHyperlink
                    ? linkCell.GetHyperlink().ExternalAddress?.OriginalString ?? linkCell.GetString()
                    : linkCell.GetString();
                if (string.IsNullOrWhiteSpace(link)) continue;
                var number = linkCell.Address.RowNumber;
                var price = sheet.Cell(number, priceColumn);
                yield return new(sheet.Name, number, sheet.Cell(number, 1).GetString(),
                    article is { } ac ? sheet.Cell(number, ac).GetString() : "",
                    link.Trim(), price.HasFormula ? price.CachedValue : price.Value,
                    currency is { } cc ? sheet.Cell(number, cc).GetString().Trim() : "", price.HasFormula);
            }
        }
    }

    private static string NormalizeCurrency(string currency) => currency.Trim().ToUpperInvariant() switch
    {
        "₽" or "РУБ" or "РУБ." or "RUR" => "RUB",
        "€" => "EUR",
        "$" => "USD",
        var code => code
    };
}
