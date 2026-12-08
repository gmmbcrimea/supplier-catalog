using System.Runtime.InteropServices;
using System.Text;

namespace SupplierCatalog;

internal sealed class SharedLaunchGuard(string path, string owner) : IDisposable
{
    private const string LockName = "SupplierCatalog.running";
    private const uint Warning = 0x30;




    internal static async Task<SharedLaunchGuard?> ConfirmLaunch(string directory, Func<string, string, Task<bool>> confirm)
    {
        var primary = Path.Combine(directory, LockName);
        var token = Guid.NewGuid().ToString("N");
        var stamp = CatalogPreferences.ThisComputerStamp;
        var owner = $"{Environment.MachineName}\n{stamp}\n{token}";
        try
        {
            // The caller already owns the machine-wide mutex, so no local instance owns these markers.
            foreach (var file in Directory.GetFiles(directory, LockName + ".*").Prepend(primary))
            {
                if (ReadIdentity(file) == stamp) File.Delete(file);
            }
            var otherSessions = Directory.GetFiles(directory, LockName + ".*");
            if (otherSessions.Length == 0 && TryCreate(primary, owner))
                return new SharedLaunchGuard(primary, owner);

            var computers = otherSessions.Prepend(primary).Select(ReadComputer)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
            var names = string.Join(", ", computers);
            if (names.Length == 0) names = "имя компьютера пока недоступно";
            if (!await confirm($"Программа занята. Компьютер: {names}.\n\n" +
                "Одновременная работа на нескольких ПК может затереть изменения в общей базе.\n\n" +
                "Если приложение на указанном ПК завершилось аварийно, запустите и закройте его на том ПК, " +
                "затем дождитесь синхронизации Яндекс Диска.", "Запустить")) return null;
            if (!await confirm("Принудительный запуск может привести к потере данных. Запустить программу?", "Запустить всё равно")) return null;

            var secondary = primary + "." + token;
            if (TryCreate(secondary, owner)) return new SharedLaunchGuard(secondary, owner);
            throw new IOException("Не удалось создать файл текущего сеанса.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox(0, $"Не удалось проверить занятость приложения в общей папке.\n\n{ex.Message}",
                "Каталог поставщиков", Warning);
            return null;
        }
    }

    private static bool TryCreate(string file, string owner)
    {
        FileStream stream;
        try { stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
        catch (IOException) when (File.Exists(file)) { return false; }
        try
        {
            using (stream)
                stream.Write(Encoding.UTF8.GetBytes(owner));
            return true;
        }
        catch
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string? ReadComputer(string file)
    {
        try { return File.ReadLines(file).FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadIdentity(string file)
    {
        try { return File.ReadLines(file).Skip(1).FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        try
        {
            if (File.ReadAllText(path) == owner) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint window, string text, string caption, uint type);
}
