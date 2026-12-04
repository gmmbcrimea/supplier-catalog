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
    private readonly TextBlock updateLabel = new()
    {
        TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button restartUpdate = new()
    {
        Content = "Перезагрузить сейчас", CornerRadius = new CornerRadius(6),
        Visibility = Visibility.Collapsed, IsEnabled = false
    };
    private readonly CancellationTokenSource updateCancellation = new();
    private IProgress<GitHubUpdates.UpdateProgress>? updateProgress;
    private bool readyToRestart;
    private bool restartingForUpdate;
    private bool settingsIdle;

    internal void StartUpdateCheck()
    {
        var fill = new Border { CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
            Background = AccentBrush(AccentPalette.Find(preferences.Accent)), Width = 0 };
        var track = new Border { Height = 4, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(65, 128, 128, 128)),
            Child = fill, Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(CommandRow(0, updateLabel, restartUpdate));
        body.Children.Add(track);
        updateBanner.Child = body;
        restartUpdate.Click += async (_, _) => await RestartForUpdate();
        var percent = 0;
        track.SizeChanged += (_, _) => fill.Width = track.ActualWidth * percent / 100;
        Closed += (_, _) => updateCancellation.Cancel();
        updateProgress = new Progress<GitHubUpdates.UpdateProgress>(state =>
        {
            if (updateCancellation.IsCancellationRequested) return;
            var version = state.Version.ToString(3);
            updateLabel.Text = state.State switch
            {
                GitHubUpdates.UpdateState.Downloading when state.Percent < 100 => $"Скачивается обновление {version}… {state.Percent}%",
                GitHubUpdates.UpdateState.Downloading => $"Обновление {version} скачано. Проверяю архив…",
                GitHubUpdates.UpdateState.Ready => $"Обновление {version} скачано. Оно установится при следующем запуске.",
                _ => "Не удалось скачать обновление. Повторная проверка — через 10 минут или при новом запуске."
            };
            readyToRestart = state.State == GitHubUpdates.UpdateState.Ready;
            UpdateRestartAvailability();
            percent = state.Percent;
            track.Visibility = state.State == GitHubUpdates.UpdateState.Downloading ? Visibility.Visible : Visibility.Collapsed;
            fill.Width = track.ActualWidth * percent / 100;
            updateBanner.Visibility = Visibility.Visible;
            QueueResize();
        });
        _ = GitHubUpdates.MonitorAsync(updateProgress, updateCancellation.Token);
    }

    private void UpdateRestartAvailability()
    {
        restartUpdate.Visibility = readyToRestart ? Visibility.Visible : Visibility.Collapsed;
        restartUpdate.IsEnabled = readyToRestart && !restartingForUpdate && (!busy || settingsIdle);
    }

    private async Task CheckForUpdates(TextBlock feedback)
    {
        if (updateProgress is null) return;
        feedback.Visibility = Visibility.Visible;
        feedback.Text = "Проверяю обновления…";
        try
        {
            var result = await GitHubUpdates.CheckAndStageAsync(updateProgress, updateCancellation.Token);
            feedback.Text = result.State switch
            {
                GitHubUpdates.UpdateState.UpToDate => $"Установлена актуальная версия {result.Version.ToString(3)}.",
                GitHubUpdates.UpdateState.Ready => $"Обновление {result.Version.ToString(3)} готово к установке.",
                GitHubUpdates.UpdateState.Failed => $"Не удалось скачать обновление {result.Version.ToString(3)}.",
                _ => "Не удалось проверить обновления. Попробуйте ещё раз."
            };
        }
        catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested) { }
    }

    private async Task RestartForUpdate()
    {
        if (!restartUpdate.IsEnabled) return;
        restartingForUpdate = true;
        UpdateRestartAvailability();
        try
        {
            if (products.Count > 0)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = root.XamlRoot, Title = "Перезапустить приложение?",
                    Content = "Несохранённые карточки будут потеряны.",
                    PrimaryButtonText = "Перезагрузить сейчас", CloseButtonText = "Отмена",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            if (!GitHubUpdates.TryStartReadyVersion(restartRequested: true))
            {
                updateLabel.Text = "Не удалось запустить установку. Попробуйте перезапустить приложение позже.";
                QueueResize();
                return;
            }
            Close();
        }
        finally
        {
            restartingForUpdate = false;
            if (!updateCancellation.IsCancellationRequested) UpdateRestartAvailability();
        }
    }
}
