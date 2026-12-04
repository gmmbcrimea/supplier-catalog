using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private static readonly Color WorkbookWarningColor = Color.FromArgb(255, 196, 43, 45);
    private readonly TextBlock lockWarning = new()
    {
        Text = "Книга Excel занята. Закройте её, если она открыта, и повторите запись.",
        TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
    };
    private DispatcherQueueTimer? workbookMonitor;
    private DispatcherQueueTimer? shakeTimer;
    private bool workbookLocked;
    private bool workbookLockObserved;
    private bool writingWorkbook;

    private void StartWorkbookMonitor()
    {
        if (workbookMonitor is not null) return;
        workbookMonitor = DispatcherQueue.CreateTimer();
        workbookMonitor.Interval = TimeSpan.FromMilliseconds(700);
        workbookMonitor.Tick += (_, _) => RefreshWorkbookLock();
        workbookMonitor.Start();
        RefreshWorkbookLock();
    }

    private void StopWorkbookMonitor()
    {
        workbookMonitor?.Stop();
        shakeTimer?.Stop();
    }

    private void RefreshWorkbookLock()
    {
        if (writingWorkbook) return;
        var locked = catalog.IsWorkbookLocked();
        if (!locked || workbookLockObserved) SetWorkbookLocked(locked);
        workbookLockObserved = locked;
    }

    private void SetWorkbookLocked(bool locked)
    {
        if (locked == workbookLocked) return;
        workbookLocked = locked;
        lockWarning.Foreground = new SolidColorBrush(root.ActualTheme == ElementTheme.Dark
            ? Color.FromArgb(255, 255, 151, 151) : WorkbookWarningColor);
        lockWarning.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ApplyAppearance();
        if (locked) ShakeWindow();
    }

    private void ShakeWindow()
    {
        if (shakeTimer is not null || !new UISettings().AnimationsEnabled) return;
        var x = AppWindow.Position.X;
        var previousX = x;
        var clock = Stopwatch.StartNew();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) =>
        {
            var position = AppWindow.Position;
            var progress = Math.Min(1, clock.Elapsed.TotalMilliseconds / 350);
            if (position.X != previousX || progress >= 1)
            {
                if (position.X == previousX) AppWindow.Move(new PointInt32(x, position.Y));
                timer.Stop();
                shakeTimer = null;
                return;
            }
            var offset = (int)Math.Round(11 * (1 - progress) * Math.Sin(progress * Math.Tau * 3.5));
            previousX = x + offset;
            if (position.X != previousX) AppWindow.Move(new PointInt32(previousX, position.Y));
        };
        shakeTimer = timer;
        timer.Start();
    }
}
