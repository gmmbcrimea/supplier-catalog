using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SupplierCatalog;

internal static class GitHubUpdates
{
    internal enum UpdateState { Downloading, Ready, Failed }
    internal sealed record UpdateProgress(Version Version, UpdateState State, int Percent = 0);
    private const string Repository = "gmmbcrimea/supplier-catalog";
    private const string AssetName = "SupplierCatalog-Windows-x64.zip";
    private const string Executable = "SupplierCatalog.exe";
    private const string AssemblyFile = "SupplierCatalog.dll";
    private const string Ready = ".ready";
    private const long MaximumArchiveBytes = 512L * 1024 * 1024;
    private static readonly Version Current = typeof(GitHubUpdates).Assembly.GetName().Version!;
    private static readonly string Root = Environment.GetEnvironmentVariable("SUPPLIER_CATALOG_UPDATE_ROOT") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SupplierCatalog", "versions");

    public static bool TryStartReadyVersion()
    {
        if (Environment.GetEnvironmentVariable(FolderUpdate.SkipUpdateVariable) == "1") return false;
        try
        {
            var ready = FindReadyVersion();
            if (ready is null) return false;
            var start = new ProcessStartInfo(Path.Combine(ready, Executable))
            {
                WorkingDirectory = ready,
                UseShellExecute = false
            };
            if (!File.Exists(Path.Combine(ready, FolderUpdate.ManifestName))) return false;
            start.ArgumentList.Add("--apply-staged-update");
            start.ArgumentList.Add(AppContext.BaseDirectory);
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(argument);
            using var next = Process.Start(start);
            return next is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    public static async Task MonitorAsync(IProgress<UpdateProgress> progress, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
            do { await CheckAndStageAsync(progress, cancellationToken); }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task CheckAndStageAsync(IProgress<UpdateProgress> progress, CancellationToken cancellationToken)
    {
        Version? downloading = null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SupplierCatalog/" + Current.ToString(3));
            using var release = await client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", cancellationToken);
            if (!release.IsSuccessStatusCode) return;
            using var document = await JsonDocument.ParseAsync(await release.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            var data = document.RootElement;
            var tag = data.GetProperty("tag_name").GetString();
            if (!TryVersion(tag, out var version) || version <= Current) return;
            var destination = Path.Combine(Root, version.ToString(3));
            if (File.Exists(Path.Combine(destination, Ready)))
            {
                progress.Report(new(version, UpdateState.Ready));
                return;
            }
            var asset = data.GetProperty("assets").EnumerateArray().FirstOrDefault(candidate =>
                candidate.GetProperty("name").GetString() == AssetName);
            if (asset.ValueKind == JsonValueKind.Undefined ||
                !asset.TryGetProperty("digest", out var digestValue) ||
                digestValue.GetString() is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal)) return;
            var expectedSize = asset.GetProperty("size").GetInt64();
            var download = asset.GetProperty("browser_download_url").GetString();
            var expectedUrl = $"https://github.com/{Repository}/releases/download/{tag}/{AssetName}";
            if (download != expectedUrl || expectedSize <= 0 || expectedSize > MaximumArchiveBytes) return;
            downloading = version;
            progress.Report(new(version, UpdateState.Downloading));
            var staged = await Stage(client, download, expectedSize, digest[7..], version, destination,
                percent => progress.Report(new(version, UpdateState.Downloading, percent)), cancellationToken);
            progress.Report(new(version, staged ? UpdateState.Ready : UpdateState.Failed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or
            OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or ArgumentException or BadImageFormatException)
        {
            Debug.WriteLine(ex);
            if (downloading is not null && !cancellationToken.IsCancellationRequested)
                progress.Report(new(downloading, UpdateState.Failed));
        }
    }

    private static async Task<bool> Stage(HttpClient client, string url, long expectedSize, string sha256,
        Version version, string destination, Action<int> report, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        var staging = Path.Combine(Root, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, AssetName);
            var extracted = Path.Combine(staging, "app");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = File.Create(archive))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                var previous = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    total += read;
                    if (total > expectedSize) return false;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    var percent = (int)(100 * total / expectedSize);
                    if (percent > previous)
                    {
                        previous = percent;
                        report(percent);
                    }
                }
                if (total != expectedSize || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256,
                    StringComparison.OrdinalIgnoreCase)) return false;
            }
            return await Task.Run(() =>
            {
                ZipFile.ExtractToDirectory(archive, extracted);
                if (!File.Exists(Path.Combine(extracted, Executable)) ||
                    !File.Exists(Path.Combine(extracted, AssemblyFile)) ||
                    AssemblyName.GetAssemblyName(Path.Combine(extracted, AssemblyFile)).Version != version) return false;
                File.WriteAllText(Path.Combine(extracted, Ready), version.ToString(3));
                try { Directory.Move(extracted, destination); }
                catch (IOException) when (File.Exists(Path.Combine(destination, Ready))) { }
                return true;
            }, cancellationToken);
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    private static string? FindReadyVersion()
    {
        if (!Directory.Exists(Root)) return null;
        return Directory.EnumerateDirectories(Root)
            .Select(path => (Path: path, Valid: TryVersion(Path.GetFileName(path), out var version), Version: version))
            .Where(item => item.Valid && item.Version > Current &&
                File.Exists(Path.Combine(item.Path, Ready)) && File.Exists(Path.Combine(item.Path, Executable)))
            .OrderByDescending(item => item.Version)
            .Select(item => item.Path).FirstOrDefault();
    }

    private static bool TryVersion(string? name, out Version version)
    {
        if (Version.TryParse(name?.TrimStart('v'), out var parsed) && parsed.Build >= 0 && parsed.Revision < 0)
        {
            version = new Version(parsed.Major, parsed.Minor, parsed.Build, 0);
            return true;
        }
        version = new Version(0, 0, 0, 0);
        return false;
    }
}
