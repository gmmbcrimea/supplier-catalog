using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace SupplierCatalog;

internal static class FolderUpdate
{
    internal const string ManifestName = "SupplierCatalog.files";
    internal const string SkipUpdateVariable = "SUPPLIER_CATALOG_SKIP_READY_ONCE";
    private const string Executable = "SupplierCatalog.exe";

    public static async Task ApplyAndRelaunchAsync(string[] arguments)
    {
        var target = Path.GetFullPath(arguments[2]);
        var source = InstallationLayout.Root;
        if (string.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(target),
            StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(source, ".ready")) ||
            !int.TryParse(arguments[3], out var launcherId) || !File.Exists(Path.Combine(target, Executable)))
            return;
        var installed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Process? launcher = null;
            try { launcher = Process.GetProcessById(launcherId); }
            catch (ArgumentException) { }
            using (launcher)
                if (launcher is not null) await launcher.WaitForExitAsync(timeout.Token);
            installed = await Task.Run(() => Install(source, target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or
            BadImageFormatException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine(ex);
        }

        var start = new ProcessStartInfo(Path.Combine(target, Executable)) { UseShellExecute = false, WorkingDirectory = target };
        if (!installed) start.Environment[SkipUpdateVariable] = "1";
        else start.Environment.Remove(SkipUpdateVariable);
        foreach (var argument in arguments.Skip(4)) start.ArgumentList.Add(argument);
        try { using var relaunched = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception ex) { Debug.WriteLine(ex); }
    }

    internal static bool Install(string source, string target)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)).ToUpperInvariant())));
        using var mutex = new Mutex(false, "SupplierCatalog-Install-" + key);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(20))) return false;
        }
        catch (AbandonedMutexException) { }
        try { return ReplaceManagedFiles(source, target); }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool ReplaceManagedFiles(string source, string target)
    {
        var current = AssemblyName.GetAssemblyName(InstallationLayout.AssemblyPath(target)).Version!;
        var incomingAssembly = InstallationLayout.AssemblyPath(source);
        var incoming = AssemblyName.GetAssemblyName(incomingAssembly).Version!;
        if (incoming <= current) return true;

        var next = ReadManifest(source);
        if (!next.Contains(Executable) || !next.Contains(Path.GetRelativePath(source, incomingAssembly)))
            throw new InvalidDataException("Состав обновления неполный.");
        if (next.Any(file => !File.Exists(Inside(source, file))))
            throw new InvalidDataException("В обновлении отсутствуют файлы из списка.");

        var targetHasManifest = File.Exists(Path.Combine(target, ManifestName));
        var previous = targetHasManifest ? ReadManifest(target) : new HashSet<string>(next, StringComparer.OrdinalIgnoreCase);
        foreach (var file in next)
            if (!previous.Contains(file) && File.Exists(Inside(target, file)))
                throw new IOException("Один из новых файлов совпадает с пользовательским файлом в папке программы.");

        var obsolete = previous.Except(next, StringComparer.OrdinalIgnoreCase).ToArray();
        var changed = new List<string>();
        var backup = Directory.CreateTempSubdirectory("SupplierCatalog-update-");
        var keepBackup = false;
        try
        {
            foreach (var file in previous.Union(next, StringComparer.OrdinalIgnoreCase))
            {
                var existing = Inside(target, file);
                if (!File.Exists(existing)) continue;
                var copy = Inside(backup.FullName, file);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(existing, copy);
            }

            foreach (var file in obsolete)
            {
                File.Delete(Inside(target, file));
                changed.Add(file);
            }
            foreach (var file in next.OrderBy(file => file.Equals(Executable, StringComparison.OrdinalIgnoreCase)))
            {
                CopyAtomically(Inside(source, file), Inside(target, file));
                changed.Add(file);
            }
            PruneObsoleteDirectories(target, obsolete);
            InstallationLayout.HideSupportFiles(target);
            return true;
        }
        catch
        {
            foreach (var file in changed.AsEnumerable().Reverse())
            {
                var copy = Inside(backup.FullName, file);
                var destination = Inside(target, file);
                try
                {
                    if (File.Exists(copy)) CopyAtomically(copy, destination);
                    else File.Delete(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    keepBackup = true;
                    Debug.WriteLine(ex);
                }
            }
            throw;
        }
        finally
        {
            if (!keepBackup)
                try { backup.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
        }
    }

    private static void PruneObsoleteDirectories(string root, IEnumerable<string> obsolete)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in obsolete)
            for (var directory = Path.GetDirectoryName(file); !string.IsNullOrEmpty(directory);
                directory = Path.GetDirectoryName(directory))
                directories.Add(directory);

        foreach (var relative in directories.OrderByDescending(directory => directory.Length))
        {
            var path = Inside(root, relative);
            try
            {
                if (Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) &&
                    !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
        }
    }

    private static HashSet<string> ReadManifest(string directory)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
        foreach (var line in File.ReadLines(Path.Combine(directory, ManifestName)))
        {
            var file = line.Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(file)) continue;
            if (Path.GetExtension(file).Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".settings.json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Список обновления содержит пользовательские данные.");
            _ = Inside(directory, file);
            files.Add(file);
        }
        return files;
    }

    private static string Inside(string directory, string relative)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (Path.IsPathRooted(relative) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetRelativePath(root, full), relative, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Некорректный путь в списке файлов обновления.");
        return full;
    }

    private static void CopyAtomically(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".update";
        FileAttributes? originalAttributes = null;
        try
        {
            File.Copy(source, temporary);
            if (File.Exists(destination))
            {
                var attributes = File.GetAttributes(destination);
                if (attributes.HasFlag(FileAttributes.Hidden))
                {
                    File.SetAttributes(destination, attributes & ~FileAttributes.Hidden);
                    originalAttributes = attributes;
                }
            }
            File.Move(temporary, destination, true);
        }
        catch
        {
            if (originalAttributes is { } attributes && File.Exists(destination))
                File.SetAttributes(destination, attributes);
            throw;
        }
        finally { File.Delete(temporary); }
    }
}
