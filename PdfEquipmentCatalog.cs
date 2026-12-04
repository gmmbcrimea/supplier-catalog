using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace SupplierCatalog;

internal static partial class Importers
{
    private static readonly Regex EquipmentCode = new(
        @"^(?:[\p{L}]{1,10}[-‑–]\d[\p{L}\d./()‑–-]*|[\p{L}]{1,10}\d[\p{L}\d./()‑–-]*[-/][\p{L}\d./()‑–-]+)$");

    private sealed record EquipmentLine(double Y, Word[] Words, string Text);
    private sealed record EquipmentColumn(double X, string Label);

    private static List<Product> ReadEquipmentCatalog(string path)
    {
        using var pdf = PdfDocument.Open(path);
        var cover = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        if (!cover.Contains("Оборудование собственного", StringComparison.OrdinalIgnoreCase) ||
            !pdf.GetPages().Any(page => ContentOrderTextExtractor.GetText(page).Contains("ПищТех", StringComparison.OrdinalIgnoreCase)))
            return [];

        var products = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in pdf.GetPages().Skip(2))
        {
            var lines = PdfLines(page, tolerance: 5).Select(words =>
                new EquipmentLine(words[0].BoundingBox.Bottom, words.OrderBy(word => word.BoundingBox.Left).ToArray(),
                    LineText(words))).ToArray();
            var artwork = page.GetImages().Where(image => image.Bounds.Width >= 85 && image.Bounds.Height >= 60).ToArray();
            var onlyPicture = artwork.Length == 1 ? new Lazy<byte[]?>(() => PdfPicture(artwork[0])) : null;
            ReadEquipmentModels(lines, onlyPicture, products);
            ReadEquipmentVariants(page, lines, onlyPicture, products);
        }
        return products.Values.ToList();
    }

    private static void ReadEquipmentModels(EquipmentLine[] lines, Lazy<byte[]?>? picture,
        Dictionary<string, Product> products)
    {
        for (var index = 0; index < lines.Length; index++)
        {
            var heading = lines[index];
            if (!heading.Text.StartsWith("Наименование параметр", StringComparison.OrdinalIgnoreCase)) continue;
            var models = heading.Words.Where(word => IsEquipmentCode(word.Text)).ToArray();
            if (models.Length == 0) continue;
            var split = new double[models.Length];
            split[0] = models[0].BoundingBox.Left - Math.Min(50, Math.Max(20, models[0].BoundingBox.Left * .18));
            for (var model = 1; model < models.Length; model++)
                split[model] = (models[model - 1].BoundingBox.Right + models[model].BoundingBox.Left) / 2;
            var specs = models.Select(_ => new List<string>()).ToArray();
            var pending = "";
            var previousY = heading.Y;
            foreach (var line in lines.Skip(index + 1))
            {
                if (previousY - line.Y > 30 || line.Y < 25 || line.Text.StartsWith("Описание", StringComparison.OrdinalIgnoreCase) ||
                    line.Text.StartsWith("Наименование параметр", StringComparison.OrdinalIgnoreCase)) break;
                previousY = line.Y;
                var name = LineText(line.Words.Where(word => word.BoundingBox.Left < split[0]));
                if (name.Length > 90) break;
                var values = Enumerable.Range(0, models.Length).Select(model => LineText(line.Words.Where(word =>
                    word.BoundingBox.Left >= split[model] &&
                    (model + 1 == models.Length || word.BoundingBox.Left < split[model + 1])))).ToArray();
                if (name.Length == 0 && pending.Length == 0) break;
                if (values.All(string.IsNullOrWhiteSpace))
                {
                    if (!name.Any(char.IsLetter)) break;
                    pending = (pending + " " + name).Trim();
                    continue;
                }
                name = (pending + " " + name).Trim();
                pending = "";
                if (!name.Any(char.IsLetter)) continue;
                for (var model = 0; model < models.Length; model++)
                {
                    var spec = Specification(name, values[model], "");
                    if (spec.Length > 0) specs[model].Add(spec);
                }
            }
            for (var model = 0; model < models.Length; model++)
            {
                if (specs[model].Count < 2) continue;
                var code = models[model].Text.Trim('«', '»', '"', ',', ';');
                var title = EquipmentTitle(lines, heading.Y, code);
                AddEquipment(products, new Product
                {
                    Name = title, Article = code, Specifications = string.Join("\n", specs[model]),
                    Description = EquipmentDescription(lines, heading.Y, code),
                    Picture = picture?.Value
                });
            }
        }
    }

    private static void ReadEquipmentVariants(Page page, EquipmentLine[] lines, Lazy<byte[]?>? picture,
        Dictionary<string, Product> products)
    {
        var columns = new List<EquipmentColumn>();
        var title = "";
        var tableY = 0d;
        var previousY = 0d;
        foreach (var line in lines)
        {
            var heading = EquipmentDimensions(line);
            var explicitProductColumn = Regex.IsMatch(line.Text, @"\b(?:Артикул|Наименование)\b", RegexOptions.IgnoreCase);
            if ((heading.Length >= 2 || (heading.Length >= 1 && explicitProductColumn)) &&
                !line.Words.Any(word => IsEquipmentCode(word.Text)))
            {
                columns = heading.ToList();
                title = EquipmentTitle(lines, line.Y, "");
                tableY = previousY = line.Y;
                continue;
            }
            if (columns.Count == 0) continue;
            if (previousY - line.Y > 35 || line.Y < 25 || line.Text.StartsWith("Описание", StringComparison.OrdinalIgnoreCase))
            {
                columns.Clear();
                continue;
            }
            previousY = line.Y;
            var codes = line.Words.Where(word => IsEquipmentCode(word.Text)).ToArray();
            if (codes.Length == 0 || !line.Words.Any(word => Regex.IsMatch(word.Text, @"^\d[\d.,xх×*-]*$"))) continue;
            var dimensions = new List<string>();
            for (var index = 0; index < columns.Count; index++)
            {
                var column = columns[index];
                var next = index + 1 < columns.Count ? columns[index + 1].X - 18 : page.Width;
                var first = column.X - 18;
                var value = LineText(line.Words.Where(word => word.BoundingBox.Left >= first &&
                    word.BoundingBox.Left < next && Regex.IsMatch(word.Text, @"^(?:\d[\d.,xх×*-]*|мм)$", RegexOptions.IgnoreCase)));
                if (value.Length > 0) dimensions.Add(Specification(column.Label, value, ""));
            }
            if (dimensions.Count == 0) continue;
            var description = EquipmentDescription(lines, tableY, "");
            foreach (var word in codes)
            {
                var code = word.Text.Trim('«', '»', '"', ',', ';');
                AddEquipment(products, new Product
                {
                    Name = title + " " + code, Article = code,
                    Specifications = string.Join("\n", dimensions), Description = description,
                    Picture = picture?.Value
                });
            }
        }
    }

    private static EquipmentColumn[] EquipmentDimensions(EquipmentLine line)
    {
        if (!line.Text.Contains("мм", StringComparison.OrdinalIgnoreCase)) return [];
        return line.Words.Select(word =>
        {
            var label = word.Text.Trim(',', ':').ToLowerInvariant() switch
            {
                "длина" => "Длина, мм", "ширина" => "Ширина, мм", "высота" => "Высота, мм",
                "габариты" or "размеры" => "Габариты, мм", _ => ""
            };
            return new EquipmentColumn(word.BoundingBox.Left, label);
        }).Where(column => column.Label.Length > 0).DistinctBy(column => column.Label).ToArray();
    }

    private static string EquipmentTitle(EquipmentLine[] lines, double y, string article)
    {
        var above = lines.Where(line => line.Y > y + 5 && line.Text.Length is >= 8 and <= 110 &&
            line.Text.Count(char.IsLetter) >= 5 && line.Words.Length <= 13 &&
            !Regex.IsMatch(line.Text, @"^(Описание|Наименование|Артикул|Габариты|Размеры|Материал|Кол-во|Содержание)", RegexOptions.IgnoreCase));
        if (article.Length > 0 && above.FirstOrDefault(line => line.Text.Contains(article, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return exact.Text;
        var headline = above.OrderByDescending(line => line.Words.Max(word => word.Letters.Max(letter => letter.PointSize)))
            .ThenBy(line => y - line.Y < -320).ThenBy(line => line.Y - y).FirstOrDefault()?.Text;
        return article.Length > 0 ? $"{headline ?? "Оборудование ПищТех"} {article}" : headline ?? "Оборудование ПищТех";
    }

    private static string EquipmentDescription(EquipmentLine[] lines, double y, string article)
    {
        var description = lines.Where(line => line.Y > y && line.Text.StartsWith("Описание:", StringComparison.OrdinalIgnoreCase))
            .OrderBy(line => line.Y - y).FirstOrDefault();
        if (description is null || description.Y - y > 320) return "";
        var text = string.Join(" ", lines.Where(line => line.Y < description.Y && line.Y > y &&
            line.Words.Length >= 8 && line.Text.Count(char.IsLetter) > 28)
            .TakeWhile(line => !line.Text.StartsWith("Описание", StringComparison.OrdinalIgnoreCase)).Select(line => line.Text));
        return article.Length == 0 || !text.Any(char.IsDigit) || text.Contains(article, StringComparison.OrdinalIgnoreCase) ? text : "";
    }

    private static bool IsEquipmentCode(string name) => EquipmentCode.IsMatch(name.Trim('«', '»', '"', ',', ';'));

    private static void AddEquipment(Dictionary<string, Product> products, Product product)
    {
        if (!products.TryGetValue(product.Article, out var existing) || product.Specifications.Length > existing.Specifications.Length)
            products[product.Article] = product;
    }
}
