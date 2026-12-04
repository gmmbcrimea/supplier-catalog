using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private readonly Border updateBanner = new()
    {
        Visibility = Visibility.Collapsed, Margin = new Thickness(20, 0, 20, 4),
        Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(45, 80, 135, 205))
    };

    internal void StartUpdateCheck()
    {
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var fill = new Border { CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
            Background = AccentBrush(AccentPalette.Find(preferences.Accent)), Width = 0 };
        var track = new Border { Height = 4, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(65, 128, 128, 128)),
            Child = fill, Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(label);
        body.Children.Add(track);
        updateBanner.Child = body;
        var percent = 0;
        track.SizeChanged += (_, _) => fill.Width = track.ActualWidth * percent / 100;
        var cancellation = new CancellationTokenSource();
        Closed += (_, _) => cancellation.Cancel();
        var progress = new Progress<GitHubUpdates.UpdateProgress>(state =>
        {
            if (cancellation.IsCancellationRequested) return;
            var version = state.Version.ToString(3);
            label.Text = state.State switch
            {
                GitHubUpdates.UpdateState.Downloading when state.Percent < 100 => $"Скачивается обновление {version}… {state.Percent}%",
                GitHubUpdates.UpdateState.Downloading => $"Обновление {version} скачано. Проверяю архив…",
                GitHubUpdates.UpdateState.Ready => $"Обновление {version} скачано. Оно установится при следующем запуске.",
                _ => "Не удалось скачать обновление. Повторная проверка — через 10 минут или при новом запуске."
            };
            percent = state.Percent;
            track.Visibility = state.State == GitHubUpdates.UpdateState.Downloading ? Visibility.Visible : Visibility.Collapsed;
            fill.Width = track.ActualWidth * percent / 100;
            updateBanner.Visibility = Visibility.Visible;
            QueueResize();
        });
        _ = GitHubUpdates.MonitorAsync(progress, cancellation.Token);
    }
}
