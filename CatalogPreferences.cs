using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupplierCatalog;

internal sealed class CatalogPreferences
{
    public string Theme { get; set; } = "system";
    public string Accent { get; set; } = "system";
    public string BackgroundMotion { get; set; } = "waves";
    public string? Workbook { get; set; }
    public bool TourSeen { get; set; }

    [JsonIgnore]
    private static string Path => Environment.GetEnvironmentVariable("SUPPLIER_CATALOG_TEST_WORKBOOK") is { } test
        ? test + ".settings.json"
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SupplierCatalog", "settings.json");

    public static CatalogPreferences Load()
    {
        try { return JsonSerializer.Deserialize<CatalogPreferences>(File.ReadAllText(Path)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, Path, true);
        }
        finally { File.Delete(temp); }
    }
}
