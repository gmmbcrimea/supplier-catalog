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
        updateBanner.Child = label;
        var closed = false;
        Closed += (_, _) => closed = true;
        var progress = new Progress<GitHubUpdates.UpdateProgress>(state =>
        {
            if (closed) return;
            var version = state.Version.ToString(3);
            label.Text = state.State switch
            {
                GitHubUpdates.UpdateState.Downloading => $"Скачивается обновление {version}…",
                GitHubUpdates.UpdateState.Ready => $"Обновление {version} скачано. Оно установится при следующем запуске.",
                _ => "Не удалось скачать обновление. Программа повторит попытку при следующем запуске."
            };
            updateBanner.Visibility = Visibility.Visible;
            QueueResize();
        });
        _ = GitHubUpdates.CheckAndStageAsync(progress);
    }
}
