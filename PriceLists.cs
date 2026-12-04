using ClosedXML.Excel;
using ExcelDataReader;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace SupplierCatalog;

internal static partial class Importers
{
    private sealed record Cell(string Text, string Link = "", byte[]? Image = null);

    public static List<Product> FromFile(string path)
    {
        IEnumerable<IEnumerable<Cell[]>> tables = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".xlsx" => Excel(path),
            ".xls" => LegacyExcel(path),
            ".docx" => Word(path),
            ".pdf" => Pdf(path),
            _ => throw new ArgumentException("Поддерживаются XLSX, XLS, DOCX и PDF.")
        };
        return tables.SelectMany(Products).ToList();
    }

    private static IEnumerable<IEnumerable<Cell[]>> Excel(string path)
    {
        using var book = new XLWorkbook(path);
        foreach (var sheet in book.Worksheets)
        {
            var range = sheet.RangeUsed();
            if (range is null) continue;
            var pictures = sheet.Pictures.Where(p => p.TopLeftCell is not null)
                .ToLookup(p => (p.TopLeftCell.Address.RowNumber, p.TopLeftCell.Address.ColumnNumber));
            var lastColumn = Math.Max(range.LastCell().Address.ColumnNumber,
                pictures.Select(group => group.Key.Item2).DefaultIfEmpty(1).Max());
            var width = lastColumn - range.FirstCell().Address.ColumnNumber + 1;
            yield return range.Rows().Select(row => Enumerable.Range(1, width).Select(row.Cell).Select(cell =>
            {
                var picture = pictures[(cell.Address.RowNumber, cell.Address.ColumnNumber)].FirstOrDefault();
                return new Cell(cell.GetFormattedString(), cell.HasHyperlink ? cell.GetHyperlink().ExternalAddress?.ToString() ?? "" : "",
                    picture?.ImageStream.ToArray());
            }).ToArray()).ToArray();
        }
    }

    private static IEnumerable<IEnumerable<Cell[]>> LegacyExcel(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = ExcelReaderFactory.CreateBinaryReader(stream);
        do
        {
            var rows = new List<Cell[]>();
            while (reader.Read())
                rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => new Cell(reader.GetValue(i)?.ToString() ?? "")).ToArray());
            yield return rows;
        } while (reader.NextResult());
    }

    private static IEnumerable<IEnumerable<Cell[]>> Word(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var content = (archive.GetEntry("word/document.xml") ?? throw new InvalidDataException("В DOCX отсутствует основной документ.")).Open();
        var doc = XDocument.Load(content);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var relations = new Dictionary<string, string>();
        if (archive.GetEntry("word/_rels/document.xml.rels") is { } entry)
        {
            using var stream = entry.Open();
            foreach (var rel in XDocument.Load(stream).Root!.Elements())
                if (rel.Attribute("Id") is { } id && rel.Attribute("Target") is { } target) relations[id.Value] = target.Value;
        }

        string Relation(string? id) => id is not null && relations.TryGetValue(id, out var target) ? target : "";
        Cell Read(XElement cell)
        {
            var target = Relation((string?)cell.Descendants(a + "blip").FirstOrDefault()?.Attribute(r + "embed"));
            var link = Relation((string?)cell.Descendants(w + "hyperlink").FirstOrDefault()?.Attribute(r + "id"));
            byte[]? image = null;
            var imagePath = target.StartsWith('/') ? target.TrimStart('/') : "word/" + target;
            if (target.Length > 0 && archive.GetEntry(imagePath) is { Length: > 0 and <= 10000000 } file)
            {
                using var source = file.Open();
                using var output = new MemoryStream();
                source.CopyTo(output);
                image = output.ToArray();
            }
            return new Cell(string.Join("\n", cell.Descendants(w + "p").Select(p =>
                string.Concat(p.Descendants(w + "t").Select(t => t.Value)))), link, image);
        }
        foreach (var table in doc.Descendants(w + "tbl"))
            yield return table.Elements(w + "tr").Select(row => row.Elements(w + "tc").Select(Read).ToArray()).ToArray();
    }

    private static IEnumerable<IEnumerable<Cell[]>> Pdf(string path)
    {
        using var pdf = PdfDocument.Open(path);
        var rows = new List<Cell[]>();
        double[]? starts = null;
        var photoColumn = -1;
        var hasText = false;
        foreach (var page in pdf.GetPages())
        {
            var images = page.GetImages().ToList();
            var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
            foreach (var word in page.GetWords().OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
            {
                if (lines.Count == 0 || Math.Abs(lines[^1][0].BoundingBox.Bottom - word.BoundingBox.Bottom) > 3)
                    lines.Add([]);
                lines[^1].Add(word);
            }
            hasText |= lines.Count > 0;
            foreach (var line in lines)
            {
                var columns = new List<(double X, string Text)>();
                double right = double.NegativeInfinity;
                foreach (var word in line.OrderBy(w => w.BoundingBox.Left))
                {
                    if (word.BoundingBox.Left - right > 11)
                        columns.Add((word.BoundingBox.Left, word.Text));
                    else
                        columns[^1] = (columns[^1].X, columns[^1].Text + " " + word.Text);
                    right = word.BoundingBox.Right;
                }
                var header = columns.Select(c => new Cell(c.Text)).ToArray();
                var kinds = header.Select(c => Heading(c.Text)).ToArray();
                if (kinds.Contains("name") && kinds.Contains("price"))
                {
                    starts = columns.Select(c => c.X).ToArray();
                    photoColumn = Array.IndexOf(kinds, "photo");
                    rows.Add(header);
                    continue;
                }
                if (starts is null) continue;
                var values = Enumerable.Repeat("", starts.Length).ToArray();
                foreach (var word in line.OrderBy(word => word.BoundingBox.Left))
                {
                    var index = Array.FindLastIndex(starts, x => x <= word.BoundingBox.Left + 3);
                    index = Math.Max(0, index);
                    values[index] = (values[index] + " " + word.Text).Trim();
                }
                var cells = values.Select(s => new Cell(s)).ToArray();
                if (photoColumn >= 0)
                {
                    var left = starts[photoColumn] - 4;
                    var end = photoColumn + 1 < starts.Length ? starts[photoColumn + 1] + 4 : double.PositiveInfinity;
                    var y = line[0].BoundingBox.Bottom;
                    var image = images.FirstOrDefault(i =>
                        (i.Bounds.Left + i.Bounds.Right) / 2 >= left &&
                        (i.Bounds.Left + i.Bounds.Right) / 2 < end &&
                        i.Bounds.Bottom - 3 <= y && i.Bounds.Top + 3 >= y);
                    if (image is not null && image.TryGetPng(out var png))
                    {
                        cells[photoColumn] = cells[photoColumn] with { Image = png };
                        images.Remove(image);
                    }
                }
                rows.Add(cells);
            }
        }
        if (!hasText) throw new InvalidDataException("В PDF нет текстового слоя. Для импорта нужен PDF с распознанным текстом или прайс Excel.");
        yield return rows;
    }

    private static string Heading(string input)
    {
        var normalized = Regex.Replace(input.Trim().ToLowerInvariant().Replace('ё', 'е'), @"[\s_]+", " ");
        if (Regex.IsMatch(normalized, @"^(наименование|название|товар|номенклатура|продукция|name|product|item name)(\b|$)")) return "name";
        if (Regex.IsMatch(normalized, @"^(цена|стоимость|(?:розничная|оптовая|закупочная) цена|ррц|price|unit price)(\b|$)")) return "price";
        if (Regex.IsMatch(normalized, @"^(технические характеристики|характеристики|specifications|specs)(\b|$)")) return "specifications";
        if (Regex.IsMatch(normalized, @"^(описание|description)(\b|$)")) return "description";
        if (Regex.IsMatch(normalized, @"^(фото|изображение|картинка|ссылка на фото|image|photo)(\b|$)")) return "photo";
        if (Regex.IsMatch(normalized, @"^(ссылка|адрес|url|link)(\b|$)")) return "link";
        if (normalized is "валюта" or "currency") return "currency";
        if (Regex.IsMatch(normalized, @"^(артикул|код товара|sku|article|part number|mpn)(\b|$)")) return "article";
        return "";
    }

    private static IEnumerable<Product> Products(IEnumerable<Cell[]> rows)
    {
        string[] columns = [];
        var priceCurrency = "";
        foreach (var row in rows)
        {
            var headings = row.Select(c => Heading(c.Text)).ToArray();
            if (headings.Contains("name") && headings.Any(h => h is "price" or "link" or "description" or "specifications" or "photo" or "article"))
            {
                columns = headings;
                var priceIndex = Array.IndexOf(columns, "price");
                var priceHeader = priceIndex < 0 ? "" : row[priceIndex].Text;
                priceCurrency = Regex.IsMatch(priceHeader, @"₽|\b(?:руб|rub)\b", RegexOptions.IgnoreCase) ? "RUB"
                    : Regex.IsMatch(priceHeader, @"€|\beur\b", RegexOptions.IgnoreCase) ? "EUR"
                    : Regex.IsMatch(priceHeader, @"\$|\busd\b", RegexOptions.IgnoreCase) ? "USD" : "";
                continue;
            }
            if (columns.Length == 0) continue;
            Cell Find(string heading)
            {
                var index = Array.IndexOf(columns, heading);
                return index >= 0 && index < row.Length ? row[index] : new Cell("");
            }
            var name = Find("name");
            var price = Find("price").Text.Trim();
            var currency = First(Find("currency").Text.Trim(), priceCurrency);
            var photo = Find("photo");
            var link = Find("link");
            var description = Find("description").Text.Trim();
            var specifications = Find("specifications").Text.Trim();
            var article = First(Find("article").Text.Trim(), ArticleFromSpecifications(specifications));
            var image = photo.Image ?? row.Select(c => c.Image).FirstOrDefault(bytes => bytes is not null);
            var photoUrl = First(photo.Link, WebUri(photo.Text.Trim())?.AbsoluteUri ?? "");
            var productUrl = First(link.Link, WebUri(link.Text.Trim())?.AbsoluteUri ?? "", name.Link);
            if (string.IsNullOrWhiteSpace(name.Text) || (columns.Contains("price") && price.Length == 0 &&
                description.Length == 0 && specifications.Length == 0 && article.Length == 0 && productUrl.Length == 0 && image is null && photoUrl.Length == 0)) continue;
            if (price.Length > 0 && currency.Length > 0 && !Regex.IsMatch(price,
                @"(?:₽|€|\$|\bруб\.?|\b[A-Z]{3})\s*$", RegexOptions.IgnoreCase))
                price += " " + currency;
            yield return new Product { Name = name.Text.Trim(), Price = price,
                Description = description, Specifications = specifications, Article = article, Link = productUrl, Photo = photoUrl, Picture = image };
        }
    }
}
