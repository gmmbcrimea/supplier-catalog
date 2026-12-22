using ClosedXML.Excel;
using ClosedXML.Excel.Drawings;
using System.Globalization;

namespace SupplierCatalog;

internal sealed class Product
{
    public string Name { get; set; } = "";
    public string Article { get; set; } = "";
    public string Link { get; set; } = "";
    public string Description { get; set; } = "";
    public string Specifications { get; set; } = "";
    public string Price { get; set; } = "";
    public string Photo { get; set; } = "";
    public string[] Photos { get; set; } = [];
    public byte[]? Picture { get; set; }
    internal string ImportNotice { get; set; } = "";
    public Product Copy() => (Product)MemberwiseClone();
}

internal sealed partial class Catalog
{
    private const string SpecificationsHeader = "Технические характеристики";
    private const string PhotoLinkHeader = "Ссылка на фото";
    private const string ArticleHeader = "Артикул";
    private const string ProductLinkHeader = "Ссылка на товар";
    private static readonly string[] Headers =
        ["Товар", ArticleHeader, "Фото", "Описание", SpecificationsHeader, "Цена", "Валюта", ProductLinkHeader, PhotoLinkHeader];
    private static readonly double[] Widths = [30, 22, 21, 64, 54, 18, 12, 43, 45];
    public string Path { get; }

    public Catalog(string? path = null)
    {
        Path = path ?? Environment.GetEnvironmentVariable("SUPPLIER_CATALOG_TEST_WORKBOOK") ??
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Каталог поставщиков", "Товары.xlsx");
    }

    private XLWorkbook Load()
    {
        try { return HasWorkbook ? new XLWorkbook(Path) : new XLWorkbook(); }
        catch (IOException ex) when (IsSharingViolation(ex) && IsWorkbookLocked())
        {
            throw new WorkbookInUseException(ex);
        }
    }

    public bool HasWorkbook => File.Exists(Path) && new FileInfo(Path).Length > 0;

    public bool IsWorkbookLocked()
    {
        try
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException error) { return IsSharingViolation(error); }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsSharingViolation(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

    private static bool IsCatalogSheet(IXLWorksheet sheet) =>
        sheet.Cell("A1").GetString() == "Товар" &&
        sheet.Cell("C1").GetString() == "Фото" &&
        ((sheet.Cell("B1").GetString() == ProductLinkHeader && sheet.Cell("E1").GetString() == "Цена") ||
         (sheet.Cell("H1").GetString() == ProductLinkHeader && sheet.Cell("F1").GetString() == "Цена"));

    public string[] Suppliers()
    {
        using var book = Load();
        return book.Worksheets.Where(IsCatalogSheet).Select(sheet => sheet.Name).ToArray();
    }

    public string AddSupplier(string input) => WithWriteLock(() => AddSupplierCore(input));

    private string AddSupplierCore(string input)
    {
        var name = input.Trim();
        if (name.Length is < 1 or > 31 || name.IndexOfAny("[]:*?/\\".ToCharArray()) >= 0 ||
            name.StartsWith('\'') || name.EndsWith('\'') || name.Any(char.IsControl))
            throw new ArgumentException("Введите название листа длиной до 31 знака без символов [ ] : * ? / \\ и крайних апострофов.");
        using var book = Load();
        var existing = book.Worksheets.FirstOrDefault(sheet => sheet.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!IsCatalogSheet(existing))
                throw new ArgumentException("Лист с таким названием уже есть. Укажите другое имя для поставщика.");
            return existing.Name;
        }
        var sheet = book.Worksheets.Add(name);
        for (var i = 0; i < Headers.Length; i++)
        {
            sheet.Cell(1, i + 1).Value = Headers[i];
            sheet.Column(i + 1).Width = Widths[i];
        }
        var header = sheet.Range(1, 1, 1, Headers.Length);
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#18384D");
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Font.Bold = true;
        sheet.Row(1).Height = 24;
        sheet.SheetView.FreezeRows(1);
        sheet.Column(8).Style.Alignment.WrapText = true;
        sheet.Column(9).Hide();
        UpdateLayout(book);
        Save(book);
        return name;
    }

    public async Task<int> Append(string supplier, Product[] products)
    {
        foreach (var product in products)
            if (product.Picture is not null)
                product.Picture = Importers.ExcelPhoto(product.Picture);
            else if (Importers.WebUri(product.Photo) is { } uri)
                product.Picture = await Importers.DownloadPhoto(uri);
        return await Task.Run(() => WithWriteLock(() => Write(supplier, products)));
    }

    private T WithWriteLock<T>(Func<T> action)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(Path).ToUpperInvariant())));
        using var mutex = new Mutex(false, "SupplierCatalog-" + key);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15)))
                throw new IOException("Другой экземпляр программы записывает книгу. Повторите попытку.");
        }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    public void PrepareForOpen() => WithWriteLock(() =>
    {
        if (!File.Exists(Path)) return false;
        using var book = Load();
        if (UpdateLayout(book)) Save(book);
        return true;
    });

    public void CopyTo(string destination) => WithWriteLock(() =>
    {
        if (!HasWorkbook) throw new InvalidOperationException("Сначала добавьте поставщика, чтобы создать книгу.");
        if (System.IO.Path.GetFullPath(destination).Equals(System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Выберите другое имя или папку. Это путь текущей базы.");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(Path, temporary);
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
        return true;
    });

    private static bool UpdateLayout(XLWorkbook book)
    {
        var changed = false;
        foreach (var sheet in book.Worksheets.Where(IsCatalogSheet).ToArray())
        {
            if (!Headers.Select((heading, index) => FindColumn(sheet, heading) == index + 1).All(match => match))
            {
                ReorderColumns(book, sheet);
                changed = true;
            }
            if (!sheet.Column(9).IsHidden)
            {
                sheet.Column(9).Hide();
                changed = true;
            }
            if (!sheet.Column(8).Style.Alignment.WrapText)
            {
                sheet.Column(8).Style.Alignment.WrapText = true;
                changed = true;
            }
        }
        return changed;
    }

    private static int? FindColumn(IXLWorksheet sheet, string heading) =>
        sheet.Row(1).CellsUsed().FirstOrDefault(cell => cell.GetString().Trim().Equals(heading,
            StringComparison.OrdinalIgnoreCase))?.Address.ColumnNumber;

    private static void ReorderColumns(XLWorkbook book, IXLWorksheet sheet)
    {
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 1;
        var lastColumn = sheet.LastColumnUsed()?.ColumnNumber() ?? Headers.Length;
        var known = Headers.Select(heading => FindColumn(sheet, heading)).ToArray();
        var columns = known.Concat(Enumerable.Range(1, lastColumn).Where(column => !known.Contains(column))
            .Select(column => (int?)column)).ToArray();
        var scratch = book.Worksheets.Add("Layout-" + Guid.NewGuid().ToString("N")[..12]);
        var widths = Enumerable.Range(1, lastColumn).Select(column => sheet.Column(column).Width).ToArray();
        var hidden = Enumerable.Range(1, lastColumn).Select(column => sheet.Column(column).IsHidden).ToArray();
        try
        {
            for (var index = 0; index < columns.Length; index++)
                if (columns[index] is { } source && source != index + 1)
                    sheet.Range(1, source, lastRow, source).CopyTo(scratch.Cell(1, source));
            for (var index = 0; index < columns.Length; index++)
            {
                var target = index + 1;
                var source = columns[index];
                if (source != target)
                {
                    sheet.Range(1, target, lastRow, target).Clear();
                    if (source is { } old) scratch.Range(1, old, lastRow, old).CopyTo(sheet.Cell(1, target));
                    else
                    {
                        sheet.Cell(1, target).Value = Headers[index];
                        sheet.Cell(1, target).Style = sheet.Cell("A1").Style;
                    }
                }
                sheet.Column(target).Width = source is { } existing ? widths[existing - 1] : Widths[index];
                if (target == 9 || (index >= Headers.Length && source is { } extra && hidden[extra - 1])) sheet.Column(target).Hide();
                else sheet.Column(target).Unhide();
            }
        }
        finally { scratch.Delete(); }
        sheet.Column(8).Style.Alignment.WrapText = true;
        for (var row = 2; row <= lastRow; row++)
        {
            if (sheet.Cell(row, 2).IsEmpty())
                Put(sheet.Cell(row, 2), Importers.ArticleFromSpecifications(sheet.Cell(row, 5).GetString()));
            sheet.Cell(row, 8).Style.Alignment.WrapText = true;
        }
        foreach (var picture in sheet.Pictures.Where(picture => picture.TopLeftCell?.Address.ColumnNumber == 3))
            FitPhoto(sheet, picture, picture.TopLeftCell.Address.RowNumber);
        if (sheet.AutoFilter.IsEnabled)
        {
            sheet.AutoFilter.Clear();
            sheet.Range(1, 1, lastRow, 8).SetAutoFilter();
        }
    }

    private int Write(string supplier, Product[] products)
    {
        using var book = Load();
        var sheet = book.Worksheet(supplier);
        UpdateLayout(book);
        var row = (sheet.LastRowUsed()?.RowNumber() ?? 1) + 1;
        var missing = 0;
        foreach (var product in products)
        {
            Put(sheet.Cell(row, 1), product.Name);
            Put(sheet.Cell(row, 2), product.Article);
            Put(sheet.Cell(row, 4), product.Description);
            Put(sheet.Cell(row, 8), product.Link, true);
            Put(sheet.Cell(row, 9), product.Photo, true);
            WritePrice(sheet, row, product.Price);
            var specs = sheet.Cell(row, 5);
            Put(specs, product.Specifications);
            specs.Style.Alignment.WrapText = true;
            specs.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            sheet.Range(row, 1, row, 8).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            sheet.Cell(row, 1).Style.Alignment.WrapText = true;
            sheet.Cell(row, 4).Style.Alignment.WrapText = true;
            sheet.Cell(row, 8).Style.Alignment.WrapText = true;
            sheet.Row(row).Height = Math.Clamp(product.Specifications.Split('\n')
                .Sum(line => Math.Max(1, Math.Ceiling(line.Length / 48.0))) * 15 + 8, 66, 390);
            if (product.Picture is { Length: > 0 })
            {
                try
                {
                    using var image = new MemoryStream(product.Picture);
                    var picture = sheet.AddPicture(image).MoveTo(sheet.Cell(row, 3), 4, 4);
                    FitPhoto(sheet, picture, row);
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or InvalidOperationException or NotSupportedException)
                {
                    missing++;
                }
            }
            else if (!string.IsNullOrWhiteSpace(product.Photo)) missing++;
            row++;
        }
        if (sheet.AutoFilter.IsEnabled) sheet.AutoFilter.Clear();
        sheet.Range(1, 1, row - 1, 8).SetAutoFilter();
        Save(book);
        return missing;
    }

    private static void FitPhoto(IXLWorksheet sheet, IXLPicture picture, int row)
    {
        var digitWidth = ClosedXML.Graphics.DefaultGraphicEngine.Instance.Value.GetMaxDigitWidth(sheet.Workbook.Style.Font, 96);
        var width = Math.Max(1, (int)Math.Floor(sheet.Column(3).Width * digitWidth) - 8);
        var scale = Math.Min((double)width / picture.OriginalWidth, 536.0 / picture.OriginalHeight);
        picture.Scale(scale, relativeToOriginal: true);
        picture.MoveTo(sheet.Cell(row, 3), 4, 4);
        sheet.Row(row).Height = Math.Max(sheet.Row(row).Height, (picture.Height + 8) * 0.75);
    }

    private static void Put(IXLCell cell, string text, bool useLink = false)
    {
        cell.Value = text.Length > 32767 ? text[..32767] : text;
        if (useLink && Importers.WebUri(text) is { } address)
            cell.SetHyperlink(new XLHyperlink(address));
    }

    private static void WritePrice(IXLWorksheet sheet, int row, string text)
    {
        if (TryParsePrice(text, out var value, out var currency))
        {
            sheet.Cell(row, 6).Value = value;
            sheet.Cell(row, 7).Value = currency;
        }
        else Put(sheet.Cell(row, 6), text);
    }

    private static bool TryParsePrice(string text, out decimal value, out string currency)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text.Trim(),
            @"^([+-]?\d[\d \u00a0\u202f]*(?:[.,]\d+)?)\s*(₽|€|\$|[A-Za-z]{3}|руб\.?)?$");
        currency = match.Groups[2].Value;
        value = 0;
        return match.Success && decimal.TryParse(
            string.Concat(match.Groups[1].Value.Where(c => !char.IsWhiteSpace(c))).Replace(',', '.'),
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private void Save(XLWorkbook book, Action? beforeReplace = null)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + "." + Guid.NewGuid().ToString("N") + ".xlsx";
        try
        {
            book.SaveAs(temp);
            beforeReplace?.Invoke();
            try { File.Move(temp, Path, true); }
            catch (IOException ex) when (IsSharingViolation(ex)) { throw new WorkbookInUseException(ex); }
            catch (UnauthorizedAccessException ex) when (IsWorkbookLocked()) { throw new WorkbookInUseException(ex); }
        }
        catch (IOException ex) when (ex is not WorkbookInUseException)
        {
            throw new IOException("Не удалось записать книгу Excel. " + ex.Message, ex);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class WorkbookInUseException(Exception inner)
    : IOException("Книга Excel занята. Закройте её, если она открыта, и повторите запись.", inner);


