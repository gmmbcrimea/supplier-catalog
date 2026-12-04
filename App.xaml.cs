using Microsoft.UI.Xaml;
namespace SupplierCatalog;
public partial class App : Application
{
    private Window? window;
    public App()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Length == 3 && args[1] == "--test-workbook")
        {
            Environment.SetEnvironmentVariable("SUPPLIER_CATALOG_TEST_WORKBOOK", args[2]);
            var folder = Path.GetDirectoryName(args[2])!;
            Directory.CreateDirectory(folder);
            var log = Path.Combine(folder, "startup.log");
            void Log(string message) => File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}\n");
            UnhandledException += (_, error) => Log(error.Exception.ToString());
            AppDomain.CurrentDomain.UnhandledException += (_, error) => Log(error.ExceptionObject.ToString() ?? "");
            Log("Initializing XAML");
        }
        InitializeComponent();
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (GitHubUpdates.TryStartReadyVersion())
        {
            Exit();
            return;
        }
        var catalogWindow = new CatalogWindow();
        window = catalogWindow;
        window.Activate();
        catalogWindow.StartUpdateCheck();
    }
}
