namespace SupplierCatalog;

internal static class InstallationLayout
{
    private const string Payload = ".app";

    internal static string Root
    {
        get
        {
            var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            return Path.GetFileName(directory).Equals(Payload, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(directory)! : directory;
        }
    }

    internal static string AssemblyPath(string root)
    {
        var application = Path.Combine(root, Payload, "SupplierCatalog.dll");
        return File.Exists(application) ? application : Path.Combine(root, "SupplierCatalog.dll");
    }

    internal static void HideSupportFiles(string root)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(Path.Combine(root, Payload))) return;
        foreach (var name in new[] { Payload, "SupplierCatalog.dll", FolderUpdate.ManifestName })
        {
            var path = Path.Combine(root, name);
            try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
    }
}
