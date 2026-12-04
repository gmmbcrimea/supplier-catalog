using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.UI.ViewManagement;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private void ApplyAppearance()
    {
        root.RequestedTheme = preferences.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        var accent = AccentPalette.Find(preferences.Accent);
        var color = accent.Id == "system"
            ? new UISettings().GetColorValue(UIColorType.Accent)
            : Windows.UI.Color.FromArgb(255, accent.R, accent.G, accent.B);
        if (workbookLocked) color = WorkbookWarningColor;
        save.Background = new SolidColorBrush(color);
        save.Foreground = new SolidColorBrush(AccentPalette.UseLightForeground(color.R, color.G, color.B)
            ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        ambient.Apply(preferences.BackgroundMotion, color, root.ActualTheme == ElementTheme.Dark);
    }

    private async Task ShowSettings()
    {
        linkLoad?.Cancel();
        var path = new TextBlock { Text = catalog.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 10, Padding = new Thickness(20, 10, 20, 10),
            VerticalAlignment = VerticalAlignment.Top };
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fileAction = false, switched = false, replayTour = false;
        var back = new Button { Content = "←  Назад", CornerRadius = new CornerRadius(6) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(back, "Назад");
        back.Click += (_, _) => { if (!fileAction) returned.TrySetResult(); };
        body.Children.Add(Row(back, new TextBlock { Text = "Настройки", FontSize = 21,
            VerticalAlignment = VerticalAlignment.Center }));
        body.Children.Add(new TextBlock { Text = "Внешний вид", FontSize = 17 });
        var appearance = new StackPanel { Spacing = 10 };
        body.Children.Add(appearance);
        body.Children.Add(new TextBlock { Text = "База данных Excel", FontSize = 17, Margin = new Thickness(0, 8, 0, 0) });
        body.Children.Add(path);

        Button FileButton(string label, Func<Task> command, bool enabled)
        {
            var button = new Button { Content = label, IsEnabled = enabled, CornerRadius = new CornerRadius(6) };
            button.Click += async (_, _) =>
            {
                if (fileAction) return;
                fileAction = true;
                settingsIdle = false;
                UpdateRestartAvailability();
                back.IsEnabled = false;
                try { await command(); }
                catch (Exception ex) { feedback.Text = ex.Message; }
                finally
                {
                    fileAction = false;
                    settingsIdle = !returned.Task.IsCompleted;
                    back.IsEnabled = true;
                    UpdateRestartAvailability();
                }
            };
            return button;
        }

        async Task Switch(string selected)
        {
            var next = new Catalog(selected);
            await Task.Run(next.Suppliers);
            var previous = preferences.Workbook;
            preferences.Workbook = selected;
            try { preferences.Save(); }
            catch { preferences.Workbook = previous; throw; }
            url.Text = "";
            catalog = next;
            RefreshWorkbookLock();
            switched = true;
            Refresh();
            path.Text = catalog.Path;
            feedback.Text = "База выбрана.";
        }

        body.Children.Add(FileButton("Выбрать базу", async () =>
        {
            if (await Pick(".xlsx") is { } selected) await Switch(selected);
        }, products.Count == 0));
        body.Children.Add(FileButton("Экспортировать базу", async () =>
        {
            if (!catalog.HasWorkbook) { feedback.Text = "Сначала добавьте поставщика, чтобы создать книгу."; return; }
            if (await PickWorkbookDestination("Товары — копия") is { } destination)
            {
                await Task.Run(() => catalog.CopyTo(destination));
                feedback.Text = "Копия сохранена.";
            }
        }, true));
        body.Children.Add(FileButton("Изменить путь сохранения", async () =>
        {
            if (await PickWorkbookDestination("Товары") is not { } destination) return;
            if (catalog.HasWorkbook) await Task.Run(() => catalog.CopyTo(destination));
            await Switch(destination);
        }, products.Count == 0));
        if (products.Count > 0) feedback.Text = "Сохраните или удалите карточки перед сменой базы.";
        body.Children.Add(feedback);
        var updateFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var tutorial = FileButton("Показать обучение", () =>
        {
            replayTour = true;
            returned.TrySetResult();
            return Task.CompletedTask;
        }, true);
        var checkUpdate = FileButton("Проверить обновления", () => CheckForUpdates(updateFeedback), true);
        body.Children.Add(Row(tutorial, checkUpdate));
        body.Children.Add(updateFeedback);
        body.Children.Add(new TextBlock
        {
            Text = "v" + typeof(CatalogWindow).Assembly.GetName().Version!.ToString(3),
            FontSize = 9, Opacity = .65, HorizontalAlignment = HorizontalAlignment.Left
        });

        void ChangeAppearance()
        {
            ApplyAppearance();
            try { preferences.Save(); }
            catch (Exception ex) { feedback.Text = ex.Message; }
        }
        BuildAppearance(appearance, ChangeAppearance);
        var motion = new ComboBox { Header = "Анимация фона", CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (id, label) in AmbientBackground.Options)
            motion.Items.Add(new ComboBoxItem { Tag = id, Content = label });
        motion.SelectedIndex = Math.Max(0, Array.FindIndex(AmbientBackground.Options, option => option.Id == preferences.BackgroundMotion));
        motion.SelectionChanged += (_, _) =>
        {
            if (motion.SelectedItem is not ComboBoxItem { Tag: string selected }) return;
            preferences.BackgroundMotion = selected;
            ChangeAppearance();
        };
        appearance.Children.Add(motion);
        var previousOffset = scroll.VerticalOffset;
        body.SizeChanged += (_, _) => QueueResize();
        scroll.Content = body;
        settingsIdle = true;
        UpdateRestartAvailability();
        scroll.ChangeView(null, 0, null, true);
        back.Focus(FocusState.Programmatic);
        void OnClosed(object sender, WindowEventArgs args) => returned.TrySetResult();
        Closed += OnClosed;
        await returned.Task;
        Closed -= OnClosed;
        settingsIdle = false;
        if (root.XamlRoot is null) return;
        UpdateRestartAvailability();
        scroll.Content = page;
        scroll.UpdateLayout();
        scroll.ChangeView(null, previousOffset, null, true);
        QueueResize();
        if (replayTour) DispatcherQueue.TryEnqueue(StartTour);
        if (!switched && products.Count == 0 && url.Text.Length > 0) QueueLinkLoad();
    }

    private void BuildAppearance(StackPanel host, Action apply)
    {
        host.Children.Add(new TextBlock { Text = "Тема приложения" });
        var themes = Row();
        host.Children.Add(themes);
        host.Children.Add(new TextBlock { Text = "Акцентный цвет", Margin = new Thickness(0, 10, 0, 0) });
        var accents = new Grid { ColumnSpacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        host.Children.Add(accents);
        var frames = new Dictionary<string, Border>();
        var rings = new Dictionary<string, Border>();

        void UpdateSelection()
        {
            var selected = AccentPalette.Find(preferences.Accent);
            var selectedColor = AccentBrush(selected);
            foreach (var pair in frames)
            {
                var active = pair.Key == preferences.Theme;
                pair.Value.BorderBrush = active ? selectedColor : new SolidColorBrush(Windows.UI.Color.FromArgb(115, 128, 128, 128));
                pair.Value.BorderThickness = new Thickness(active ? 3 : 1);
            }
            foreach (var pair in rings)
                pair.Value.BorderBrush = pair.Key == selected.Id
                    ? (root.ActualTheme == ElementTheme.Dark ? new SolidColorBrush(Microsoft.UI.Colors.White) : new SolidColorBrush(Microsoft.UI.Colors.Black))
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        foreach (var (id, label) in new[] { ("light", "Светлая"), ("dark", "Тёмная"), ("system", "Авто") })
        {
            var frame = new Border { Width = 102, Height = 78, CornerRadius = new CornerRadius(9), Child = ThemePreview(id) };
            frames.Add(id, frame);
            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(frame);
            card.Children.Add(new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center });
            themes.Children.Add(AppearanceButton(label, card, () =>
            {
                preferences.Theme = id;
                apply();
                UpdateSelection();
            }));
        }
        foreach (var option in AccentPalette.Options)
        {
            Brush brush = AccentBrush(option);
            if (option.Id == "system")
            {
                var gradient = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
                gradient.GradientStops.Add(new GradientStop { Color = Microsoft.UI.Colors.DodgerBlue, Offset = 0 });
                gradient.GradientStops.Add(new GradientStop { Color = Microsoft.UI.Colors.MediumPurple, Offset = .48 });
                gradient.GradientStops.Add(new GradientStop { Color = Microsoft.UI.Colors.Coral, Offset = 1 });
                brush = gradient;
            }
            var dot = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = brush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var ring = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(2), Child = dot };
            rings.Add(option.Id, ring);
            var button = AppearanceButton(option.Name, ring, () =>
            {
                preferences.Accent = option.Id;
                apply();
                UpdateSelection();
            });
            Grid.SetColumn(button, accents.ColumnDefinitions.Count);
            accents.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            accents.Children.Add(button);
        }
        UpdateSelection();
        root.ActualThemeChanged += OnThemeChanged;
        host.Unloaded += (_, _) => root.ActualThemeChanged -= OnThemeChanged;
        void OnThemeChanged(FrameworkElement sender, object args) => UpdateSelection();
    }

    private static SolidColorBrush AccentBrush(AccentOption option) => new(option.Id == "system"
        ? new UISettings().GetColorValue(UIColorType.Accent)
        : Windows.UI.Color.FromArgb(255, option.R, option.G, option.B));

    private static Button AppearanceButton(string label, UIElement content, Action click)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
            BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new CornerRadius(8)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private static Grid ThemePreview(string id)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        if (id == "system")
        {
            grid.Children.Add(PreviewHalf(false, "Aa"));
            var dark = PreviewHalf(true, "");
            Grid.SetColumn(dark, 1);
            grid.Children.Add(dark);
        }
        else
        {
            var preview = PreviewHalf(id == "dark", "Aa");
            Grid.SetColumnSpan(preview, 2);
            grid.Children.Add(preview);
        }
        return grid;
    }

    private static Border PreviewHalf(bool dark, string text)
    {
        var foreground = dark ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 35, 40, 46);
        var lines = new StackPanel { Spacing = 5, Margin = new Thickness(7, 4, 7, 5) };
        lines.Children.Add(new Border { Height = 5, Width = 6, HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Gold) });
        lines.Children.Add(new TextBlock { Text = text, Height = 22, FontSize = 17, Foreground = new SolidColorBrush(foreground) });
        foreach (var width in new[] { 1.0, 0.8, 0.94 })
        {
            lines.Children.Add(new Border { Height = 2, MaxWidth = 95 * width,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(95, foreground.R, foreground.G, foreground.B)) });
        }
        return new Border { Background = new SolidColorBrush(dark
            ? Windows.UI.Color.FromArgb(255, 35, 40, 46) : Windows.UI.Color.FromArgb(255, 246, 248, 251)), Child = lines };
    }

    private async Task<string?> PickWorkbookDestination(string suggestedName)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add("Книга Excel", new[] { ".xlsx" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
