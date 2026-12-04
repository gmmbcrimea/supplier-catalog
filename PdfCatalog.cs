using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace SupplierCatalog;

internal static partial class Importers
{
    private static List<List<Word>> PdfLines(Page page, double tolerance = 3)
    {
        var lines = new List<List<Word>>();
        foreach (var word in page.GetWords().OrderByDescending(word => word.BoundingBox.Bottom)
            .ThenBy(word => word.BoundingBox.Left))
        {
            if (lines.Count == 0 || Math.Abs(lines[^1][0].BoundingBox.Bottom - word.BoundingBox.Bottom) > tolerance)
                lines.Add([]);
            lines[^1].Add(word);
        }
        return lines;
    }

    private static List<Product> ReadPdfCatalog(string path)
    {
        using var pdf = PdfDocument.Open(path);
        var products = new List<Product>();
        foreach (var page in pdf.GetPages())
        {
            var lines = PdfLines(page);
            var split = page.Width * .66;
            var headings = lines.Select(line => (Y: line[0].BoundingBox.Bottom,
                Name: Regex.Match(LineText(line.Where(word => word.BoundingBox.Left < split)),
                    @"«[^»]+»\s*МОДЕЛЬ\s*\d+", RegexOptions.IgnoreCase).Value))
                .Where(entry => entry.Name.Length > 0).ToArray();
            if (headings.Length == 0) continue;
            var articles = lines.Select(line => (Y: line[0].BoundingBox.Bottom,
                Code: Regex.Match(LineText(line.Where(word => word.BoundingBox.Left >= split)),
                    @"(?:Арт\.?|Артикул)\s*:?\s*([\p{L}\d-]*\d[\p{L}\d-]*)", RegexOptions.IgnoreCase).Groups[1].Value))
                .Where(entry => entry.Code.Length > 0).ToArray();
            var images = page.GetImages().Where(image => image.Bounds.Left < page.Width * .34 &&
                image.Bounds.Right < page.Width * .35 && image.Bounds.Width >= 40 && image.Bounds.Height >= 40).ToArray();
            for (var index = 0; index < headings.Length; index++)
            {
                var heading = headings[index];
                var article = articles.Where(entry => Math.Abs(entry.Y - heading.Y) <= 8)
                    .OrderBy(entry => Math.Abs(entry.Y - heading.Y)).FirstOrDefault().Code;
                if (string.IsNullOrEmpty(article)) continue;
                var bottom = index + 1 < headings.Length ? headings[index + 1].Y + 8 : 24;
                var band = lines.Where(line => line[0].BoundingBox.Bottom < heading.Y - 8 &&
                    line[0].BoundingBox.Bottom > bottom).ToArray();
                var description = string.Join(" ", band.Select(line => LineText(line.Where(word =>
                    word.BoundingBox.Left >= page.Width * .34 && word.BoundingBox.Left < split)))
                    .Where(text => text.Length > 0));
                var detail = band.Select(line => LineText(line.Where(word => word.BoundingBox.Left >= split))).ToArray();
                var technical = string.Join(" ", detail);
                var material = Regex.Match(technical, @"Материал:\s*(.+?)(?=\s+\d|$)", RegexOptions.IgnoreCase).Groups[1].Value;
                var size = Regex.Match(technical, @"\d+\s*[*×xх]\s*\d+\s*мм", RegexOptions.IgnoreCase).Value;
                var mass = Regex.Match(technical, @"\d+(?:[.,]\d+)?\s*кг", RegexOptions.IgnoreCase).Value;
                var volume = Regex.Match(technical, @"\d+[.,]\d+\s*м\s*3?", RegexOptions.IgnoreCase).Value;
                var specs = new[]
                {
                    Specification("Материал", material, ""), Specification("Размер", size, ""),
                    Specification("Вес", mass, ""), Specification("Объём", volume.Length > 0
                        ? Regex.Match(volume, @"\d+[.,]\d+").Value + " м³" : "", "")
                };
                var candidates = images.Where(image =>
                    (image.Bounds.Bottom + image.Bounds.Top) / 2 > bottom &&
                    (image.Bounds.Bottom + image.Bounds.Top) / 2 < heading.Y + 12)
                    .OrderBy(image => image.Bounds.Left);
                byte[]? picture = null;
                foreach (var image in candidates)
                {
                    picture = PdfPicture(image);
                    if (picture is not null) break;
                }
                products.Add(new Product { Name = heading.Name, Article = article, Description = description,
                    Specifications = string.Join("\n", specs.Where(text => text.Length > 0)), Picture = picture });
            }
        }
        return products;
    }

    private static string LineText(IEnumerable<Word> words) =>
        string.Join(" ", words.OrderBy(word => word.BoundingBox.Left).Select(word => word.Text));

    private static byte[]? PdfPicture(IPdfImage image)
    {
        if (image.TryGetPng(out var picture) && picture?.Length > 0) return picture;
        var raw = image.RawBytes;
        return raw.Length is >= 3 and <= 10_000_000 && raw[0] == 255 && raw[1] == 216 && raw[2] == 255
            ? raw.ToArray() : null;
    }
}
