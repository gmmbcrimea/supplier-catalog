using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow : Window
{
    private Catalog catalog;
    private readonly CatalogPreferences preferences = CatalogPreferences.Load();
    private static readonly string[] PriceExtensions = [".xlsx", ".xls", ".docx", ".doc", ".pdf"];
    private static readonly string[] PhotoExtensions = [".png", ".jpg", ".jpeg"];
    private (Border Card, Border Tile, Border Hint, Func<string, Task> Load)? manualPhotoDrop;
    private readonly ComboBox supplier = new() { PlaceholderText = "Выберите поставщика", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox url = new() { Header = "Ссылка на товар", PlaceholderText = "https://…" };
    private readonly StackPanel cards = new() { Spacing = 16 };
    private readonly StackPanel actions = new() { Spacing = 12 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<Product> products = [];
    private readonly Dictionary<Product, Border> priceCards = [];
    private readonly Button save;
    private readonly Button manual;
    private readonly Button cancelPrice;
    private readonly Grid statusRow;
    private (Product Product, Border Panel)? manualDraft;
    private (Product Product, Border Panel, string Input)? webDraft;
    private readonly Button browserButton;
    private readonly Grid root = new();
    private readonly AmbientBackground ambient = new();
    private readonly StackPanel page = new() { Spacing = 12, Padding = new Thickness(20, 10, 20, 16),
        VerticalAlignment = VerticalAlignment.Top };
    private readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top };
    private const int TitleBarHeight = 38;
    private bool resizeQueued;
    private bool initialSizeApplied;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? resizeTimer;
    private int targetHeight;
    private int targetWidth;
    private CancellationTokenSource? linkLoad;
    private Grid? browserPage;
    private Grid? savedOverlay;
    private bool busy;

    public CatalogWindow()
    {
        catalog = new Catalog(preferences.Workbook);
        Title = Environment.GetEnvironmentVariable("SUPPLIER_CATALOG_TEST_WORKBOOK") is null
            ? "Каталог поставщиков" : "Каталог поставщиков — тестовая копия";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        AppWindow.SetIcon(Path.Combine(assets, "Catalog.ico"));
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }
        var titleBar = new Grid { Height = TitleBarHeight, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        var titleContent = Row(new Image
        {
            Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center,
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(assets, "Catalog.png")))
        }, new TextBlock
        {
            Text = Title, FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        });
        titleContent.Margin = new Thickness(20, 0, 0, 0);
        titleBar.Children.Add(titleContent);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        Grid.SetRowSpan(ambient.Surface, 3);
        root.Children.Add(ambient.Surface);
        root.Children.Add(titleBar);
        Grid.SetRow(updateBanner, 1);
        root.Children.Add(updateBanner);
        updateBanner.SizeChanged += (_, _) => QueueResize();
        var refreshPrices = IconButton("Обновить цены", RefreshPrices, new FontIcon { Glyph = "\uE72C", FontSize = 17 });
        var addSupplier = IconButton("Добавить поставщика", AddSupplier, new FontIcon { Glyph = "\uE710", FontSize = 17 });
        var openExcel = IconButton("Открыть Excel", OpenBook, new Image
        {
            Width = 20, Height = 20,
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(assets, "Excel.png")))
        });
        var settings = IconButton("Настройки", ShowSettings, new FontIcon { Glyph = "\uE713", FontSize = 17 });
        actions.Children.Add(CommandRow(2, refreshPrices, addSupplier, supplier, openExcel, settings));
        browserButton = IconButton("Открыть в браузере", LoadWithBrowser, new FontIcon { Glyph = "\uE774", FontSize = 17 });
        var import = IconButton("Импортировать прайс", LoadPrice, ImportIcon());
        browserButton.VerticalAlignment = import.VerticalAlignment = VerticalAlignment.Bottom;
        actions.Children.Add(CommandRow(0, url, browserButton, import));
        save = Button("Добавить в базу", Save);
        manual = Button("Добавить вручную", () =>
        {
            if (manualDraft is { } existing)
                RemoveCard(existing.Product, existing.Panel);
            else if (webDraft is { } loaded && loaded.Panel.Child is StackPanel fields &&
                fields.Children.FirstOrDefault() is TextBox firstField)
                firstField.Focus(FocusState.Programmatic);
            else if (Selected())
            {
                linkLoad?.Cancel();
                var draft = new Product { Link = url.Text.Trim() };
                manualDraft = (draft, AddCard(draft));
            }
            return Task.CompletedTask;
        });
        var add = new Grid { ColumnSpacing = 8 };
        add.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        add.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        manual.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(manual, 1);
        add.Children.Add(save);
        add.Children.Add(manual);
        actions.Children.Add(add);
        AddTourStep(addSupplier, "Новый поставщик", "Введите название поставщика, и приложение добавит для него лист в книге.");
        AddTourStep(supplier, "Куда записать товар", "Выберите поставщика, на лист которого нужно записать товар.");
        AddTourStep(openExcel, "Книга каталога", "Откройте текущую книгу, чтобы посмотреть уже сохранённые позиции.");
        AddTourStep(settings, "Оформление и база", "Выберите тему, акцент и эффект фона. Здесь же можно подключить другую книгу или сохранить копию текущей.");
        AddTourStep(url, "Импорт по ссылке", "Вставьте адрес страницы товара. Как только приложение прочитает данные, появится карточка для проверки.");
        AddTourStep(browserButton, "Просмотр страницы", "Откройте товар во встроенном браузере и извлеките данные с загруженной страницы.");
        AddTourStep(import, "Импорт из файла", "Откройте прайс Word, Excel или PDF. Можно также перетащить файл из Проводника прямо в окно.");
        AddTourStep(save, "Запись товара", "Сверьте название, цену и характеристики. Нажмите «Добавить в базу», чтобы сохранить карточку в Excel.");
        AddTourStep(manual, "Ручной ввод", "Создайте пустую карточку без сайта или прайса. Если товар уже загружен, кнопка переведёт курсор в его поля.");
        AddTourStep(refreshPrices, "Обновление цен", "Приложение проверит цены по сохранённым ссылкам на всех листах поставщиков.");
        AddTourStep(restartUpdate, "Установка обновления", "Если новая версия уже скачана, перезапустите приложение, чтобы установить её.");
        page.Children.Add(actions);
        page.Children.Add(lockWarning);
        cancelPrice = Button("Отмена", CancelPriceImport);
        ToolTipService.SetToolTip(cancelPrice, "Удалить все несохранённые карточки из прайсов");
        status.VerticalAlignment = VerticalAlignment.Center;
        statusRow = CommandRow(0, status, cancelPrice);
        page.Children.Add(statusRow);
        page.Children.Add(cards);
        scroll.Content = page;
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);
        Content = root;
        root.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        root.AllowDrop = true;
        root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnPriceDragOver), true);
        root.AddHandler(UIElement.DropEvent, new DragEventHandler(OnPriceDrop), true);
        root.DragLeave += (_, _) => HidePhotoDropHint();
        root.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) =>
        {
            var position = args.GetCurrentPoint(root).Position;
            ambient.FollowPointer(position.X, position.Y);
        }), true);
        root.PointerExited += (_, args) =>
        {
            var position = args.GetCurrentPoint(root).Position;
            if (position.X <= 0 || position.Y <= 0 || position.X >= root.ActualWidth || position.Y >= root.ActualHeight)
                ambient.ResetPointer();
        };
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) ambient.ResetPointer();
        };
        supplier.CornerRadius = url.CornerRadius = new CornerRadius(6);
        ApplyAppearance();
        SetTitleBar(titleBar);
        TrackWindowDrag();
        url.TextChanged += (_, _) => QueueLinkLoad();
        supplier.SelectionChanged += (_, _) => QueueLinkLoad();
        Closed += (_, _) => { linkLoad?.Cancel(); priceRefresh?.Cancel(); resizeTimer?.Stop(); ambient.Dispose(); StopWorkbookMonitor(); };
        root.Loaded += async (_, _) =>
        {
            QueueResize();
            StartWorkbookMonitor();
            await RunCommand(async () =>
            {
                try
                {
                    var result = await Task.Run(catalog.MergeConflictCopies);
                    if (result.Copies > 0)
                    {
                        Show($"Объединено копий книги: {result.Copies}. Добавлено строк: {result.Rows}. Перенесено в архив: {result.Archived}.",
                            result.Archived == result.Copies ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                    }
                }
                finally { Refresh(); }
            });
            if (!preferences.TourSeenHere) DispatcherQueue.TryEnqueue(StartTour);
        };
        page.SizeChanged += (_, _) => QueueResize();
        UpdateControls();
    }

    private void QueueResize()
    {
        if (resizeQueued || root.XamlRoot is null) return;
        resizeQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            resizeQueued = false;
            if (root.XamlRoot is not { } xamlRoot) return;
            var scale = xamlRoot.RasterizationScale;
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var width = Math.Min((int)Math.Round(560 * scale), work.Width);
            var frame = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
            var bannerHeight = updateBanner.Visibility == Visibility.Visible
                ? updateBanner.ActualHeight + updateBanner.Margin.Top + updateBanner.Margin.Bottom : 0;
            var bodyHeight = browserPage is not null ? 520 : (scroll.Content as FrameworkElement)?.ActualHeight ?? 0;
            var contentHeight = bodyHeight + TitleBarHeight + bannerHeight;
            var availableBelow = Math.Max(1, work.Y + work.Height - AppWindow.Position.Y);
            var height = Math.Min(availableBelow, (int)Math.Ceiling(contentHeight * scale) + frame);
            if (height <= TitleBarHeight * scale) return;
            ResizeTo(width, height);
        });
    }

    private void ResizeTo(int width, int height)
    {
        if (resizeTimer is not null && targetWidth == width && targetHeight == height) return;
        resizeTimer?.Stop();
        resizeTimer = null;
        var start = AppWindow.Size;
        if (initialSizeApplied && start.Width == width && start.Height == height) return;
        if (!initialSizeApplied || start.Width != width || Math.Abs(start.Height - height) < 3 ||
            !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            initialSizeApplied = true;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
            return;
        }

        targetWidth = width;
        targetHeight = height;
        var time = System.Diagnostics.Stopwatch.StartNew();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) =>
        {
            var progress = Math.Min(1, time.Elapsed.TotalMilliseconds / 230);
            var eased = progress * progress * (3 - 2 * progress);
            var current = (int)Math.Round(start.Height + (height - start.Height) * eased);
            if (AppWindow.Size.Height != current)
                AppWindow.Resize(new Windows.Graphics.SizeInt32(width, current));
            if (progress < 1) return;
            timer.Stop();
            resizeTimer = null;
        };
        resizeTimer = timer;
        timer.Start();
    }

    private static StackPanel Row(params UIElement[] elements)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var element in elements) row.Children.Add(element);
        return row;
    }

    private static Grid CommandRow(int stretchColumn, params FrameworkElement[] elements)
    {
        var row = new Grid { ColumnSpacing = 8 };
        for (var index = 0; index < elements.Length; index++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition
                { Width = index == stretchColumn ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(elements[index], index);
            row.Children.Add(elements[index]);
        }
        return row;
    }

    private Button IconButton(string label, Func<Task> command, UIElement icon)
    {
        var button = Button(label, command);
        button.Content = icon;
        button.Width = 36;
        button.Height = 32;
        button.Padding = new Thickness(0);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private static Viewbox ImportIcon()
    {
        var icon = new Canvas { Width = 20, Height = 20 };
        void Line(params (double X, double Y)[] coordinates)
        {
            var points = new PointCollection();
            foreach (var (x, y) in coordinates) points.Add(new Windows.Foundation.Point(x, y));
            icon.Children.Add(new Microsoft.UI.Xaml.Shapes.Polyline { Points = points, StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round, Stroke = new SolidColorBrush(Microsoft.UI.Colors.MediumSeaGreen) });
        }
        Line((3, 12), (3, 17), (17, 17), (17, 12));
        Line((10, 2), (10, 13));
        Line((6, 9), (10, 13), (14, 9));
        return new Viewbox { Width = 19, Height = 19, Child = icon };
    }

    private Button Button(string label, Func<Task> command)
    {
        var button = new Button { Content = label, CornerRadius = new CornerRadius(6) };
        button.Click += async (_, _) => await RunCommand(command);
        return button;
    }

    private async Task RunCommand(Func<Task> command)
    {
        if (busy || tourOverlay is not null) return;
        busy = true;
        UpdateControls();
        try { await command(); }
        catch (Exception ex) { Show(ex.Message, InfoBarSeverity.Error); }
        finally { busy = false; UpdateControls(); }
    }

    private void UpdateControls()
    {
        UpdateRestartAvailability();
        foreach (var control in actions.Children.OfType<Panel>().SelectMany(r => r.Children).OfType<Control>())
            control.IsEnabled = !busy;
        supplier.IsEnabled = !busy && products.Count == 0;
        url.IsEnabled = !busy;
        browserButton.IsEnabled = !busy && Importers.WebUri(url.Text.Trim()) is not null;
        save.IsEnabled = !busy && linkLoad is null && products.Count > 0;
        cancelPrice.IsEnabled = !busy;
        UpdateStatusRow();
        cards.Visibility = products.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Show(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        status.Text = severity == InfoBarSeverity.Error ? "Ошибка. " + message : message;
        status.Visibility = string.IsNullOrEmpty(status.Text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateStatusRow();
    }

    private void UpdateStatusRow()
    {
        cancelPrice.Visibility = priceCards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        statusRow.Visibility = status.Visibility == Visibility.Visible || priceCards.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task CancelPriceImport()
    {
        var count = priceCards.Count;
        if (count == 0) return Task.CompletedTask;
        products.RemoveAll(priceCards.ContainsKey);
        foreach (var panel in priceCards.Values) cards.Children.Remove(panel);
        priceCards.Clear();
        MarkFilled(url, webDraft?.Input == url.Text.Trim());
        Show($"Карточки из прайсов удалены: {count}.");
        return Task.CompletedTask;
    }

    private void Refresh(string? selected = null)
    {
        var names = catalog.Suppliers();
        supplier.ItemsSource = names;
        supplier.SelectedItem = selected ?? names.FirstOrDefault();
    }

    private bool Selected()
    {
        if (supplier.SelectedItem is string) return true;
        Show("Выберите или добавьте поставщика.", InfoBarSeverity.Warning);
        return false;
    }

    private async Task AddSupplier()
    {
        if (products.Count > 0) { Show("Сохраните или удалите карточки перед сменой поставщика."); return; }
        var name = new TextBox { Header = "Название" };
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Новый поставщик", Content = name,
            PrimaryButtonText = "Добавить", CloseButtonText = "Отмена", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            Refresh(catalog.AddSupplier(name.Text));
            Show("Поставщик выбран.");
        }
    }

    private void QueueLinkLoad()
    {
        if (url.Text.Length > 0) DismissSaved();
        if (linkLoad is not null && (status.Text == "Загружаю страницу…" || status.Text == Importers.BrowserLoadingMessage ||
            status.Text.StartsWith("Сайт временно недоступен (HTTP 503). Повторяю"))) status.Text = "";
        linkLoad?.Cancel();
        linkLoad = null;
        var input = url.Text.Trim();
        if (input.Length == 0)
        {
            if (webDraft is { } web) RemoveCard(web.Product, web.Panel);
            if (manualDraft is { } draft) RemoveCard(draft.Product, draft.Panel);
            MarkFilled(url, false);
            Show("");
            UpdateControls();
            return;
        }
        var alreadyLoaded = webDraft?.Input == input;
        MarkFilled(url, alreadyLoaded);
        UpdateControls();
        if (alreadyLoaded || Importers.WebUri(input) is null) return;
        if (webDraft is { } old) RemoveCard(old.Product, old.Panel);
        if (manualDraft is { } manual && manual.Product.Link != input) RemoveCard(manual.Product, manual.Panel);
        UpdateControls();
        if (!Selected()) return;
        linkLoad = new CancellationTokenSource();
        UpdateControls();
        _ = LoadUrl(input, linkLoad);
    }

    private async Task LoadUrl(string input, CancellationTokenSource pending)
    {
        try
        {
            await Task.Delay(600, pending.Token);
            Show("Загружаю страницу…");
            var product = await Importers.FromWeb(input, pending.Token, message =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (linkLoad == pending && !pending.IsCancellationRequested) Show(message);
                });
            });
            pending.Token.ThrowIfCancellationRequested();
            SetWebCard(product, input);
            MarkFilled(url, true);
            Show(WebCardMessage(product));
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!pending.IsCancellationRequested) Show(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (linkLoad == pending)
            {
                linkLoad = null;
                UpdateControls();
            }
            pending.Dispose();
        }
    }

    private async Task LoadWithBrowser()
    {
        if (!Selected()) return;
        linkLoad?.Cancel();
        var address = Importers.WebUri(url.Text.Trim()) ??
            throw new ArgumentException("Введите полный адрес товара, начинающийся с https:// или http://.");
        WebView2? browser = null;
        var message = new TextBlock
        {
            Text = "Открываю браузер…",
            TextWrapping = TextWrapping.Wrap
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(message,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var translate = new TranslateTransform();
        var segment = new Border
        {
            CornerRadius = new CornerRadius(2), Background = AccentBrush(AccentPalette.Find(preferences.Accent)),
            HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = translate
        };
        var loading = new Border
        {
            Height = 4, CornerRadius = new CornerRadius(2), Child = segment,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(65, 128, 128, 128))
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(loading, "Загрузка страницы товара");
        var animations = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var progressTimer = DispatcherQueue.CreateTimer();
        progressTimer.Interval = TimeSpan.FromMilliseconds(30);
        void DrawProgress()
        {
            var width = loading.ActualWidth;
            var length = width / 4;
            if (!animations)
            {
                segment.Width = length;
                translate.X = 0;
                return;
            }
            var left = (width + length) * ((clock.ElapsedMilliseconds % 1250) / 1250.0) - length;
            translate.X = Math.Max(0, left);
            segment.Width = Math.Max(0, Math.Min(width, left + length) - translate.X);
        }
        progressTimer.Tick += (_, _) => DrawProgress();
        loading.SizeChanged += (_, _) => DrawProgress();
        var completion = new TaskCompletionSource<Product?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var back = new Button { Content = "Назад", CornerRadius = new CornerRadius(6) };
        var extract = new Button { Content = "Извлечь данные", IsEnabled = false, CornerRadius = new CornerRadius(6) };
        back.Click += (_, _) => completion.TrySetResult(null);
        var heading = new TextBlock { Text = "Страница товара", VerticalAlignment = VerticalAlignment.Center };
        var header = new StackPanel { Spacing = 8 };
        header.Children.Add(CommandRow(1, back, heading, extract));
        header.Children.Add(message);
        header.Children.Add(loading);
        var openExternal = new Button
        {
            Content = "Открыть в обычном браузере",
            CornerRadius = new CornerRadius(6),
            Visibility = Visibility.Collapsed
        };
        openExternal.Click += async (_, _) =>
        {
            try
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(address))
                    message.Text = "Не удалось открыть ссылку в браузере Windows.";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                message.Text = "Не удалось открыть ссылку в браузере Windows.";
            }
        };
        header.Children.Add(openExternal);
        var content = new Grid { Padding = new Thickness(20, 10, 20, 16), RowSpacing = 8 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition());
        content.Children.Add(header);
        Grid.SetRow(content, 2);
        ulong? navigationId = null;
        var navigationFinished = false;
        var errorPage = false;
        var pageLoaded = false;
        var extracting = false;
        void SetPageStatus(string text, bool pending)
        {
            message.Text = text;
            loading.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
            if (pending && animations) progressTimer.Start();
            else progressTimer.Stop();
            extract.IsEnabled = pageLoaded && !extracting;
            if (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(message) is { } peer)
                peer.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        async Task InitializeBrowser()
        {
            try
            {
                var view = new WebView2();
                browser = view;
                Grid.SetRow(view, 1);
                content.Children.Add(view);
                view.NavigationStarting += (_, args) =>
                {
                    if (completion.Task.IsCompleted) return;
                    navigationId = args.NavigationId;
                    navigationFinished = false;
                    errorPage = false;
                    pageLoaded = false;
                    openExternal.Visibility = Visibility.Collapsed;
                    SetPageStatus("Загружаю страницу товара…", true);
                };
                view.NavigationCompleted += (_, args) =>
                {
                    if (completion.Task.IsCompleted || args.NavigationId != navigationId) return;
                    navigationFinished = true;
                    pageLoaded = (args.IsSuccess || pageLoaded) && !errorPage && args.HttpStatusCode < 400 &&
                        Importers.WebUri(view.Source?.AbsoluteUri) is not null;
                    var text = pageLoaded && args.IsSuccess
                        ? "Страница открыта. Выберите нужный товар или вариант и нажмите «Извлечь данные»."
                        : pageLoaded ? "Страница открылась частично. Можно извлечь доступные данные."
                        : args.HttpStatusCode >= 400 ? $"Сайт вернул HTTP {args.HttpStatusCode}."
                        : $"Не удалось загрузить страницу ({args.WebErrorStatus}).";
                    if (!extracting || !pageLoaded) SetPageStatus(text, false);
                    openExternal.Visibility = pageLoaded ? Visibility.Collapsed : Visibility.Visible;
                };
                var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SupplierCatalog", "WebView2");
                var environment = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateWithOptionsAsync(
                    null, profile, null);
                if (completion.Task.IsCompleted) return;
                await view.EnsureCoreWebView2Async(environment);
                if (completion.Task.IsCompleted) return;
                var core = view.CoreWebView2;
                core.ContentLoading += (_, args) =>
                {
                    if (args.NavigationId == navigationId) errorPage = args.IsErrorPage;
                };
                core.DOMContentLoaded += async (_, args) =>
                {
                    var id = args.NavigationId;
                    bool IsCurrent() => !completion.Task.IsCompleted && id == navigationId && !navigationFinished && !errorPage;
                    if (!IsCurrent()) return;
                    try
                    {
                        var readable = await view.ExecuteScriptAsync("""
                            (() => {
                                const status = performance.getEntriesByType('navigation')[0]?.responseStatus;
                                return document.body !== null && !(status >= 400);
                            })()
                            """);
                        if (!IsCurrent() || readable != "true" || Importers.WebUri(view.Source?.AbsoluteUri) is null)
                            return;
                        pageLoaded = true;
                        SetPageStatus("Можно извлечь данные. Остальные ресурсы страницы ещё загружаются.", false);
                    }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                };
                view.Source = address;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                if (!completion.Task.IsCompleted)
                {
                    var error = ex.HResult == unchecked((int)0x80070002)
                        ? "Не удалось запустить встроенный браузер. Проверьте установку Microsoft Edge WebView2 Runtime."
                        : $"Не удалось запустить встроенный браузер (0x{ex.HResult:X8}).";
                    SetPageStatus(error, false);
                    openExternal.Visibility = Visibility.Visible;
                }
            }
        }
        extract.Click += async (_, _) =>
        {
            var currentNavigation = navigationId;
            var view = browser;
            var current = Importers.WebUri(view?.Source?.AbsoluteUri);
            if (extracting || view?.CoreWebView2 is null || current is null || !pageLoaded) return;
            try
            {
                extracting = true;
                SetPageStatus("Извлекаю данные товара…", true);
                bool IsCurrent() => !completion.Task.IsCompleted && pageLoaded && currentNavigation == navigationId;
                if (DnsProductId(address) is { } dnsId)
                {
                    var product = await ExtractDnsProduct(view, current, dnsId, IsCurrent);
                    if (IsCurrent()) completion.TrySetResult(product);
                    return;
                }
                var json = await view.ExecuteScriptAsync("document.documentElement.outerHTML.slice(0, 6000000)");
                if (!IsCurrent()) return;
                var html = System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? "";
                completion.TrySetResult(Importers.ParseHtml(html, current, current.AbsoluteUri));
            }
            catch (Exception ex)
            {
                if (!completion.Task.IsCompleted && currentNavigation == navigationId) SetPageStatus(ex.Message, false);
            }
            finally
            {
                extracting = false;
                if (!completion.Task.IsCompleted) extract.IsEnabled = pageLoaded;
            }
        };
        void OnWindowClosed(object sender, WindowEventArgs args) => completion.TrySetResult(null);
        Closed += OnWindowClosed;
        try
        {
            browserPage = content;
            scroll.Visibility = Visibility.Collapsed;
            root.Children.Add(content);
            if (animations) progressTimer.Start();
            QueueResize();
            // Let the page and progress indicator render before WebView2 starts initialization.
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!completion.Task.IsCompleted) _ = InitializeBrowser();
            })) completion.TrySetResult(null);
            var product = await completion.Task;
            if (product is null) return;
            SetWebCard(product, url.Text.Trim());
            Show(WebCardMessage(product));
        }
        finally
        {
            Closed -= OnWindowClosed;
            progressTimer.Stop();
            browser?.Close();
            root.Children.Remove(content);
            browserPage = null;
            scroll.Visibility = Visibility.Visible;
            QueueResize();
        }
    }

    private async Task<string?> Pick(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task LoadPrice()
    {
        if (!Selected()) return;
        var path = await Pick(PriceExtensions);
        if (path is null) return;
        await ImportPrice(path);
    }

    private void OnPriceDragOver(object sender, DragEventArgs args)
    {
        if (busy || tourOverlay is not null || !ReferenceEquals(scroll.Content, page) || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        args.AcceptedOperation = DataPackageOperation.Copy;
        if (manualPhotoDrop is { } photo) photo.Hint.Visibility = Visibility.Visible;
        args.DragUIOverride.Caption = IsOverPhotoTile(args) ? "Поместите фото сюда" : "Импортировать прайс";
        args.Handled = true;
    }

    private async void OnPriceDrop(object sender, DragEventArgs args)
    {
        HidePhotoDropHint();
        if (busy || tourOverlay is not null || !ReferenceEquals(scroll.Content, page) || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var photoTarget = IsOverPhotoTile(args) ? manualPhotoDrop : null;
        args.Handled = true;
        var deferral = args.GetDeferral();
        string[] paths = [];
        try
        {
            paths = (await args.DataView.GetStorageItemsAsync()).OfType<StorageFile>()
                .Select(file => file.Path)
                .ToArray();
        }
        catch (Exception ex)
        {
            Show(ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally { deferral.Complete(); }

        await RunCommand(async () =>
        {
            if (photoTarget is { } photo && manualPhotoDrop?.Card == photo.Card)
            {
                var image = paths.FirstOrDefault(path => PhotoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
                if (image is not null)
                {
                    await photo.Load(image);
                    return;
                }
            }
            paths = paths.Where(path => PriceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
            if (paths.Length == 0)
            {
                Show(photoTarget is not null ? "Перетащите фото в формате PNG или JPEG."
                    : "Перетащите прайс в формате XLS, XLSX, DOC, DOCX или PDF.", InfoBarSeverity.Warning);
                return;
            }
            if (Selected()) await ImportPrice(paths);
        });
    }

    private void HidePhotoDropHint()
    {
        if (manualPhotoDrop is { } photo) photo.Hint.Visibility = Visibility.Collapsed;
    }

    private bool IsOverPhotoTile(DragEventArgs args)
    {
        if (manualPhotoDrop is not { } photo) return false;
        var point = args.GetPosition(photo.Tile);
        return point.X >= 0 && point.Y >= 0 && point.X < photo.Tile.ActualWidth && point.Y < photo.Tile.ActualHeight;
    }

    private async Task ImportPrice(params string[] paths)
    {
        Show("Читаю прайс…");
        var imported = await Task.Run(() => paths.SelectMany(Importers.FromFile).ToList());
        foreach (var product in imported) priceCards.Add(product, AddCard(product, imported: true));
        Show(imported.Count == 0 ? "Товарные строки не найдены. Проверьте заголовки таблицы или добавьте товар вручную."
            : $"Найдено строк: {imported.Count}. Проверьте карточки перед записью.",
            imported.Count == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
    }

    private Border AddCard(Product product, bool imported = false)
    {
        var fields = new StackPanel { Spacing = 8, Padding = new Thickness(16) };
        var panel = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(110, 128, 128, 128)), Child = fields };
        fields.Children.Add(Field("Товар", product.Name, text => product.Name = text, imported));
        var photoRow = new Grid { ColumnSpacing = 12 };
        photoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        photoRow.ColumnDefinitions.Add(new ColumnDefinition());
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(Field("Артикул", product.Article, text => product.Article = text, imported));
        details.Children.Add(Field("Цена с валютой", product.Price, text => product.Price = text, imported));
        var photoLink = Field("Ссылка на фото", product.Photo, text => product.Photo = text, imported);
        details.Children.Add(photoLink);
        Grid.SetColumn(details, 1);
        photoRow.Children.Add(details);
        var photo = new TextBlock { Text = product.Picture is null ? "Нет фото" : "Фото из прайса",
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6) };
        var preview = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, "Предпросмотр фото товара");
        var photoTile = new Grid();
        photoTile.RowDefinitions.Add(new RowDefinition());
        photoTile.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        photoTile.Children.Add(photo);
        photoTile.Children.Add(preview);
        var transparentWhite = new CheckBox { Content = "Без белого", FontSize = 12, MinWidth = 0 };
        ToolTipService.SetToolTip(transparentWhite, "Сделать белый цвет прозрачным в предпросмотре");
        Grid.SetRow(transparentWhite, 1);
        photoTile.Children.Add(transparentWhite);
        var tile = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            BorderBrush = panel.BorderBrush, Padding = new Thickness(4), Child = photoTile };
        photoRow.Children.Add(tile);
        fields.Children.Add(photoRow);
        fields.Children.Add(Field("Описание", product.Description, text => product.Description = text, imported, true));
        fields.Children.Add(Field("Технические характеристики", product.Specifications, text => product.Specifications = text, imported, true));
        fields.Children.Add(Field("Ссылка на товар", product.Link, text => product.Link = text, imported));
        preview.ImageOpened += (_, _) => photo.Visibility = Visibility.Collapsed;
        preview.ImageFailed += (_, _) =>
        {
            preview.Visibility = Visibility.Collapsed;
            photo.Visibility = Visibility.Visible;
        };
        var previewRevision = 0;
        string? cachedPhotoLink = null;
        byte[]? cachedPhoto = null;
        async Task RefreshPhotoPreview()
        {
            var revision = ++previewRevision;
            var address = Importers.WebUri(product.Photo.Trim());
            photo.Visibility = Visibility.Visible;
            preview.Source = null;
            preview.Visibility = Visibility.Collapsed;
            var removeWhite = transparentWhite.IsChecked == true;
            var bytes = product.Picture;
            if (bytes is null && address is not null && removeWhite)
            {
                if (cachedPhotoLink != address.AbsoluteUri || cachedPhoto is null)
                {
                    var downloaded = await Importers.DownloadPhoto(address);
                    if (revision != previewRevision) return;
                    cachedPhotoLink = address.AbsoluteUri;
                    cachedPhoto = downloaded;
                }
                bytes = cachedPhoto;
            }
            if (bytes is { Length: > 0 })
            {
                await ShowPhotoPreview(preview, bytes, removeWhite, () => revision == previewRevision);
            }
            else if (address is not null && !removeWhite)
            {
                preview.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(address) { DecodePixelWidth = 240 };
                preview.Visibility = Visibility.Visible;
            }
        }
        var choices = product.Photos;
        if (choices.Length > 1)
        {
            var index = Math.Max(0, Array.IndexOf(choices, product.Photo));
            void AddPhotoArrow(int direction, string glyph, string label, HorizontalAlignment alignment)
            {
                var button = new Button
                {
                    Content = new FontIcon { Glyph = glyph, FontSize = 14,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
                    Width = 30, Height = 30, MinWidth = 0, MinHeight = 0,
                    Padding = new Thickness(0), CornerRadius = new CornerRadius(15),
                    BorderThickness = new Thickness(2),
                    BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.White),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 27, 27, 27)),
                    HorizontalAlignment = alignment, VerticalAlignment = VerticalAlignment.Center
                };
                button.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 65, 65, 65));
                button.Resources["ButtonBorderBrushPointerOver"] = button.BorderBrush;
                button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 16, 16));
                button.Resources["ButtonBorderBrushPressed"] = button.BorderBrush;
                ToolTipService.SetToolTip(button, label);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
                button.Click += async (_, _) =>
                {
                    index = (index + direction + choices.Length) % choices.Length;
                    product.Picture = null;
                    photo.Text = "Нет фото";
                    photoLink.Text = product.Photo = choices[index];
                    await RefreshPhotoPreview();
                };
                photoTile.Children.Add(button);
            }
            AddPhotoArrow(-1, "\uE76B", "Предыдущее фото", HorizontalAlignment.Left);
            AddPhotoArrow(1, "\uE76C", "Следующее фото", HorizontalAlignment.Right);
        }
        photoLink.LostFocus += async (_, _) => await RefreshPhotoPreview();
        transparentWhite.Checked += async (_, _) => await RefreshPhotoPreview();
        transparentWhite.Unchecked += async (_, _) => await RefreshPhotoPreview();
        _ = RefreshPhotoPreview();
        async Task LoadPhoto(string path)
        {
            if (new FileInfo(path).Length > 10_000_000) throw new InvalidOperationException("Максимальный размер фото — 10 МБ.");
            product.Picture = await File.ReadAllBytesAsync(path);
            photo.Text = Path.GetFileName(path);
            await RefreshPhotoPreview();
        }
        if (!imported)
        {
            var prompt = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            prompt.Children.Add(ImportIcon());
            prompt.Children.Add(new TextBlock { Text = "Поместите фото сюда", TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
            var hint = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 24, 38, 51)),
                IsHitTestVisible = false, Visibility = Visibility.Collapsed, Child = prompt };
            Grid.SetRowSpan(hint, 2);
            photoTile.Children.Add(hint);
            manualPhotoDrop = (panel, tile, hint, LoadPhoto);
        }
        fields.Children.Add(Row(Button("Выбрать фото", async () =>
        {
            var path = await Pick(PhotoExtensions);
            if (path is not null) await LoadPhoto(path);
        }), Button("Удалить карточку", () =>
        {
            RemoveCard(product, panel);
            return Task.CompletedTask;
        })));
        cards.Children.Add(panel);
        products.Add(product);
        return panel;
    }

    private static async Task ShowPhotoPreview(Image preview, byte[] bytes, bool removeWhite, Func<bool> isCurrent)
    {
        preview.Visibility = Visibility.Collapsed;
        try
        {
            if (removeWhite)
            {
                bytes = await Task.Run(() => TransparentWhitePreview(bytes));
                if (!isCurrent() || bytes.Length == 0) return;
            }
            using var source = new MemoryStream(bytes, writable: false);
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 240 };
            using var stream = source.AsRandomAccessStream();
            await bitmap.SetSourceAsync(stream);
            if (!isCurrent()) return;
            preview.Source = bitmap;
            preview.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private static byte[] TransparentWhitePreview(byte[] bytes)
    {
        using var data = SkiaSharp.SKData.CreateCopy(bytes);
        using var codec = SkiaSharp.SKCodec.Create(data);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 24_000_000) return [];
        using var original = SkiaSharp.SKBitmap.Decode(codec);
        if (original is null) return [];
        var scale = Math.Min(1, 240.0 / Math.Max(original.Width, original.Height));
        var info = new SkiaSharp.SKImageInfo(Math.Max(1, (int)Math.Round(original.Width * scale)),
            Math.Max(1, (int)Math.Round(original.Height * scale)), SkiaSharp.SKColorType.Rgba8888,
            SkiaSharp.SKAlphaType.Unpremul);
        using var thumbnail = original.Resize(info, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
        if (thumbnail is null) return [];
        var pixels = thumbnail.Pixels;
        for (var index = 0; index < pixels.Length; index++)
        {
            var pixel = pixels[index];
            if (pixel.Red == 255 && pixel.Green == 255 && pixel.Blue == 255)
                pixels[index] = SkiaSharp.SKColors.Transparent;
        }
        thumbnail.Pixels = pixels;
        using var png = thumbnail.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return png?.ToArray() ?? [];
    }

    private void RemoveCard(Product product, Border panel)
    {
        products.Remove(product);
        priceCards.Remove(product);
        if (manualPhotoDrop?.Card == panel) manualPhotoDrop = null;
        if (manualDraft?.Product == product) manualDraft = null;
        if (webDraft?.Product == product) webDraft = null;
        cards.Children.Remove(panel);
        MarkFilled(url, products.Any(item => item.Link == url.Text.Trim()));
    }

    private static string WebCardMessage(Product product) =>
        product.ImportNotice.Length > 0 ? product.ImportNotice :
        string.IsNullOrWhiteSpace(product.Specifications)
            ? "Карточка загружена. Характеристики не найдены. Проверьте страницу через глобус или заполните поле вручную."
            : "Проверьте карточку товара. Пустые поля можно заполнить вручную.";

    private void SetWebCard(Product product, string input)
    {
        if (webDraft is { } existing) RemoveCard(existing.Product, existing.Panel);
        if (manualDraft is { } manual) RemoveCard(manual.Product, manual.Panel);
        webDraft = (product, AddCard(product, imported: true), input);
        MarkFilled(url, true);
    }

    private static TextBox Field(string title, string text, Action<string> update, bool imported, bool multiline = false)
    {
        var box = new TextBox { Header = title, AcceptsReturn = multiline, CornerRadius = new CornerRadius(6),
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, Text = text };
        if (multiline) box.MaxHeight = 200;
        if (imported) MarkFilled(box, !string.IsNullOrWhiteSpace(text));
        box.TextChanged += (_, _) =>
        {
            update(box.Text);
            if (imported) MarkFilled(box, !string.IsNullOrWhiteSpace(box.Text));
        };
        return box;
    }

    private static void MarkFilled(TextBox box, bool filled)
    {
        if (!filled)
        {
            box.ClearValue(Control.BorderBrushProperty);
            box.ClearValue(Control.BackgroundProperty);
            return;
        }
        box.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 54, 153, 94));
        box.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(45, 54, 153, 94));
    }

    private async Task Save()
    {
        if (!Selected() || products.Count == 0) return;
        if (workbookLocked && catalog.IsWorkbookLocked())
        {
            ShakeWindow();
            return;
        }
        SetWorkbookLocked(false);
        workbookLockObserved = false;
        if (products.Any(p => string.IsNullOrWhiteSpace(p.Name)))
        {
            Show("Заполните название в каждой карточке.", InfoBarSeverity.Warning);
            return;
        }
        var name = (string)supplier.SelectedItem!;
        var snapshot = products.Select(p => p.Copy()).ToArray();
        cards.IsHitTestVisible = false;
        writingWorkbook = true;
        Show("Записываю товары в Excel…");
        try
        {
            var missing = await catalog.Append(name, snapshot);
            cards.Children.Clear();
            products.Clear();
            priceCards.Clear();
            manualDraft = null;
            manualPhotoDrop = null;
            webDraft = null;
            url.Text = "";
            Show(missing == 0 ? $"Записано товаров: {snapshot.Length}."
                : $"Записано товаров: {snapshot.Length}. Не удалось встроить фото: {missing}.",
                missing == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            _ = ShowSaved("Успешно добавлено", $"Товаров записано в Excel: {snapshot.Length}");
        }
        catch (WorkbookInUseException ex)
        {
            SetWorkbookLocked(true);
            Show(ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            writingWorkbook = false;
            cards.IsHitTestVisible = true;
        }
    }

    private async Task ShowSaved(string heading, string text)
    {
        var dark = root.ActualTheme == ElementTheme.Dark;
        var tone = dark ? Windows.UI.Color.FromArgb(255, 24, 24, 24) : Windows.UI.Color.FromArgb(255, 245, 245, 245);
        DismissSaved();
        var overlay = new Grid { Opacity = 0, IsHitTestVisible = false };
        overlay.Background = new AcrylicBrush { TintColor = tone, TintOpacity = 0.28, FallbackColor = tone };
        var title = new TextBlock
        {
            Text = heading,
            FontSize = 21,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center
        };
        var detail = new TextBlock { Text = text, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var message = new StackPanel { Spacing = 6 };
        message.Children.Add(title);
        message.Children.Add(detail);
        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 42, 42, 42) : Microsoft.UI.Colors.White),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(96, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(26, 22, 26, 22),
            Child = message
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(title,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        overlay.Children.Add(card);
        Grid.SetRowSpan(overlay, 3);
        root.Children.Add(overlay);
        savedOverlay = overlay;
        try
        {
            await Fade(overlay, 0, 1, 200);
            if (savedOverlay != overlay) return;
            if (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(title) is { } peer)
                peer.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged);
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            if (savedOverlay == overlay) await Fade(overlay, 1, 0, 200);
        }
        finally { if (savedOverlay == overlay) DismissSaved(); }
    }

    private void DismissSaved()
    {
        if (savedOverlay is null) return;
        root.Children.Remove(savedOverlay);
        savedOverlay = null;
    }

    private static Task Fade(UIElement target, double from, double to, int milliseconds)
    {
        target.Opacity = to;
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return Task.CompletedTask;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, nameof(UIElement.Opacity));
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) => completed.TrySetResult();
        storyboard.Begin();
        return Task.WhenAny(completed.Task, Task.Delay(milliseconds + 100));
    }

    private async Task OpenBook()
    {
        if (!catalog.HasWorkbook)
            Show("Книга появится после добавления первого поставщика.");
        else
        {
            if (!catalog.IsWorkbookLocked())
            {
                writingWorkbook = true;
                try { await Task.Run(catalog.PrepareForOpen); }
                finally { writingWorkbook = false; }
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(catalog.Path) { UseShellExecute = true });
        }
    }
}
