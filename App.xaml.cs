using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
namespace SupplierCatalog;
public partial class App : Application
{
    private Window? window;
    private SingleInstanceGate? runningInstance;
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
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length >= 4 && commandLine[1] == "--apply-staged-update")
        {
            await FolderUpdate.ApplyAndRelaunchAsync(commandLine);
            Exit();
            return;
        }
        runningInstance = SingleInstanceGate.TryAcquire();
        if (runningInstance is null)
        {
            await SingleInstanceGate.RequestActivationAsync();
            Exit();
            return;
        }
        InstallationLayout.HideSupportFiles(InstallationLayout.Root);
        if (GitHubUpdates.TryStartReadyVersion())
        {
            runningInstance.Dispose();
            Exit();
            return;
        }
        var catalogWindow = new CatalogWindow();
        window = catalogWindow;
        catalogWindow.Closed += (_, _) => runningInstance.Dispose();
        window.Activate();
        runningInstance.Listen(BringWindowForward);
        catalogWindow.StartUpdateCheck();
    }

    private void BringWindowForward()
    {
        var current = window;
        current?.DispatcherQueue.TryEnqueue(() =>
        {
            if (current.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            current.Activate();
            SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(current));
        });
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
}
