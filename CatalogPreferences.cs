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
    public string? TourComputer { get; set; }

    [JsonIgnore]
    public bool TourSeenHere => TourSeen && string.Equals(TourComputer, ComputerStamp.Value, StringComparison.Ordinal);

    internal static string ThisComputerStamp => ComputerStamp.Value;

    private static readonly Lazy<string> ComputerStamp = new(() =>
    {
        string? identity = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                identity = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        var bytes = System.Text.Encoding.UTF8.GetBytes((identity ?? Environment.MachineName).Trim().ToUpperInvariant());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    });

    public void MarkTourSeen()
    {
        TourSeen = true;
        TourComputer = ComputerStamp.Value;
        Save();
    }

    [JsonIgnore]
    private static string Path => Environment.GetEnvironmentVariable("SUPPLIER_CATALOG_TEST_WORKBOOK") is { } test
        ? test + ".settings.json"
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SupplierCatalog", "settings.json");

    public static CatalogPreferences Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<CatalogPreferences>(File.ReadAllText(Path)) ?? new();
            if (settings.TourSeen && settings.TourComputer is null)
            {
                settings.TourComputer = ComputerStamp.Value;
                try { settings.Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return settings;
        }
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
