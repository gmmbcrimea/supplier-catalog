using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private CancellationTokenSource? priceRefresh;

    private async Task RefreshPrices()
    {
        DismissSaved();
        if (!catalog.HasWorkbook)
        {
            Show("В книге пока нет товаров со ссылками.");
            return;
        }
        if (catalog.IsWorkbookLocked())
        {
            SetWorkbookLocked(true);
            ShakeWindow();
            return;
        }

        linkLoad?.Cancel();
        using var request = new CancellationTokenSource();
        priceRefresh = request;
        writingWorkbook = true;
        Show("Читаю ссылки из книги Excel…");
        PriceRefreshResult result;
        try
        {
            var progress = new Progress<(int Done, int Total)>(value =>
            {
                if (priceRefresh == request && !request.IsCancellationRequested)
                    Show($"Проверяю цены: {value.Done} из {value.Total}.");
            });
            result = await catalog.RefreshPrices(progress, request.Token);
            request.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            ShakeWindow();
            Show(ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            priceRefresh = null;
            writingWorkbook = false;
        }

        if (result.Total == 0)
        {
            Show("В книге нет товаров со ссылками.");
            return;
        }

        var summary = $"Проверено позиций: {result.Total}. Цен изменено: {result.Updated}.";
        if (result.Failures.Count == 0)
        {
            Show(summary, InfoBarSeverity.Success);
            _ = ShowSaved("Цены успешно обновлены", $"Проверено: {result.Total} · Изменено: {result.Updated}");
            return;
        }

        Show($"{summary} Не удалось обновить: {result.Failures.Count}.", InfoBarSeverity.Warning);
        ShakeWindow();
        var list = new ListView { MaxHeight = 250, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = false };
        foreach (var item in result.Failures)
        {
            list.Items.Add(new TextBlock
            {
                Text = $"{item.Product}\n{item.Sheet}, строка {item.Row} · {item.Reason}",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 5)
            });
        }
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(list);
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            Title = $"Необновлённые позиции ({result.Failures.Count})",
            Content = details,
            CloseButtonText = "Закрыть"
        };
        await dialog.ShowAsync();
    }
}
