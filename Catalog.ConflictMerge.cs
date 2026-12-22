using ClosedXML.Excel;
using ClosedXML.Excel.Drawings;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IOPath = System.IO.Path;

namespace SupplierCatalog;

internal sealed partial class Catalog
{
    internal sealed record MergeResult(int Copies, int Rows, int Archived);
    private sealed record BookStamp(long Length, DateTime Modified, DateTime Created)
    {
        public static BookStamp? Read(string file)
        {
            var info = new FileInfo(file);
            return info.Exists ? new(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc) : null;
        }
    }

    public MergeResult MergeConflictCopies() => WithWriteLock(() =>
    {
        var main = IOPath.GetFullPath(Path);
        var directory = IOPath.GetDirectoryName(main)!;
        if (!Directory.Exists(directory)) return new MergeResult(0, 0, 0);
        var stem = IOPath.GetFileNameWithoutExtension(main);
        var pattern = new Regex("^" + Regex.Escape(stem) + @" \([0-9]+\)\.xlsx$", RegexOptions.IgnoreCase);
        var copies = Directory.EnumerateFiles(directory, "*.xlsx")
            .Where(file => pattern.IsMatch(IOPath.GetFileName(file)))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .Select(file => (File: file, Stamp: BookStamp.Read(file))).ToArray();
        if (copies.Length == 0) return new MergeResult(0, 0, 0);
        if (IsWorkbookLocked()) throw new WorkbookInUseException(new IOException("Книга открыта."));

        var original = BookStamp.Read(main);
        using var book = Load();
        var changed = UpdateLayout(book);
        var added = 0;
        foreach (var copy in copies)
        {
            using var source = new XLWorkbook(copy.File);
            if (source.Worksheets.Any(sheet => !IsCatalogSheet(sheet)))
                throw new IOException($"В копии «{IOPath.GetFileName(copy.File)}» есть листы неизвестного формата. Копии оставлены для проверки.");
            UpdateLayout(source);
            foreach (var sourceSheet in source.Worksheets.ToArray())
            {
                if (!book.Worksheets.TryGetWorksheet(sourceSheet.Name, out var target))
                {
                    sourceSheet.CopyTo(book, sourceSheet.Name);
                    added += DataRows(sourceSheet).Count();
                    changed = true;
                    continue;
                }
                if (!IsCatalogSheet(target))
                    throw new IOException($"Лист «{target.Name}» в основной книге имеет другой формат.");
                var columns = Math.Max(sourceSheet.LastColumnUsed()?.ColumnNumber() ?? 1, Headers.Length);
                for (var index = Headers.Length + 1; index <= columns; index++)
                {
                    var existing = target.Cell(1, index);
                    var incoming = sourceSheet.Cell(1, index);
                    if (existing.IsEmpty() && !incoming.IsEmpty())
                    {
                        incoming.CopyTo(existing);
                        changed = true;
                    }
                    else if (existing.GetString() != incoming.GetString())
                        throw new IOException($"В копии и основной книге разные дополнительные столбцы на листе «{target.Name}».");
                }
                var count = MergeRows(target, sourceSheet, columns);
                changed |= count > 0;
                added += count;
            }
        }
        changed |= UpdateLayout(book);

        void CheckVersions()
        {
            if (BookStamp.Read(main) != original || copies.Any(copy => copy.Stamp is null || BookStamp.Read(copy.File) != copy.Stamp))
                throw new IOException("Яндекс Диск обновил одну из книг во время объединения. Повторите запуск после синхронизации.");
        }

        if (changed) Save(book, CheckVersions);
        else CheckVersions();

        var saved = BookStamp.Read(main);
        var archived = 0;
        var archive = IOPath.Combine(directory, "Объединённые копии", Guid.NewGuid().ToString("N"));
        foreach (var copy in copies)
        {
            if (BookStamp.Read(main) != saved || BookStamp.Read(copy.File) != copy.Stamp) break;
            try
            {
                Directory.CreateDirectory(archive);
                File.Move(copy.File, IOPath.Combine(archive, IOPath.GetFileName(copy.File)));
                archived++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
        return new MergeResult(copies.Length, added, archived);
    });

    private static IEnumerable<IXLRow> DataRows(IXLWorksheet sheet) =>
        sheet.RowsUsed().Where(row => row.RowNumber() > 1 && !row.Cell(1).IsEmpty());

    private static int MergeRows(IXLWorksheet target, IXLWorksheet source, int columns)
    {
        var targetPhotos = PicturesByRow(target);
        var sourcePhotos = PicturesByRow(source);
        var available = DataRows(target).GroupBy(row => Key(row, targetPhotos[row.RowNumber()]))
            .ToDictionary(group => group.Key, group => group.Count());
        var next = (target.LastRowUsed()?.RowNumber() ?? 1) + 1;
        var start = next;
        foreach (var row in DataRows(source))
        {
            var pictures = sourcePhotos[row.RowNumber()];
            var key = Key(row, pictures);
            if (available.TryGetValue(key, out var count) && count > 0)
            {
                available[key] = count - 1;
                continue;
            }

            var destination = target.Row(next);
            source.Range(row.RowNumber(), 1, row.RowNumber(), columns).CopyTo(destination.Cell(1));
            destination.Height = row.Height;
            foreach (var picture in pictures)
            {
                using var image = new MemoryStream(picture.ImageStream.ToArray());
                var copy = target.AddPicture(image).MoveTo(destination.Cell(picture.TopLeftCell.Address.ColumnNumber), 4, 4);
                copy.Width = picture.Width;
                copy.Height = picture.Height;
            }
            next++;
        }
        if (next != start)
        {
            if (target.AutoFilter.IsEnabled) target.AutoFilter.Clear();
            target.Range(1, 1, next - 1, 8).SetAutoFilter();
        }
        return next - start;
    }

    private static ILookup<int, IXLPicture> PicturesByRow(IXLWorksheet sheet) => sheet.Pictures
        .Where(picture => picture.TopLeftCell is not null).ToLookup(picture => picture.TopLeftCell.Address.RowNumber);

    private static string Key(IXLRow row, IEnumerable<IXLPicture> pictures) =>
        JsonSerializer.Serialize(new
        {
            Cells = row.CellsUsed().Where(cell => !cell.IsEmpty()).Select(cell => new
            {
                Column = cell.Address.ColumnNumber,
                Type = cell.DataType,
                Value = cell.DataType == XLDataType.Number
                    ? cell.GetDouble().ToString("G15", CultureInfo.InvariantCulture)
                    : cell.Value.ToString(CultureInfo.InvariantCulture),
                Formula = cell.HasFormula ? cell.FormulaR1C1 : null
            }).ToArray(),
            Pictures = pictures.Select(picture => Convert.ToHexString(SHA256.HashData(picture.ImageStream.ToArray())))
                .Order(StringComparer.Ordinal).ToArray()
        });
}
