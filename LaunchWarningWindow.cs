using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace SupplierCatalog;

internal sealed class LaunchWarningWindow : Window
{
    private readonly TextBlock heading = new() { FontSize = 23, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock details = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly Button launch = new() { CornerRadius = new CornerRadius(8) };
    private readonly Button exit = new() { Content = "Выйти", CornerRadius = new CornerRadius(8) };
    private readonly StackPanel body = new() { Spacing = 16, Padding = new Thickness(22, 12, 22, 20),
        VerticalAlignment = VerticalAlignment.Top };
    private readonly FontIcon watermark = new() { Glyph = "\uE72E", FontSize = 116, Opacity = .12,
        IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 28, 0),
        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 100, 114)) };
    private TaskCompletionSource<bool>? answer;
    private Storyboard? motion;
    private bool closed;

    internal LaunchWarningWindow()
    {
        Title = "Каталог поставщиков";
        ExtendsContentIntoTitleBar = true;
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        AppWindow.SetIcon(Path.Combine(assets, "Catalog.ico"));
        AppWindow.Resize(new SizeInt32(550, 310));
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.IsResizable = presenter.IsMaximizable = false;

        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        var gradient = new LinearGradientBrush { EndPoint = new Windows.Foundation.Point(1, 1) };
        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 104, 24, 39), Offset = 0 });
        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 38, 24, 33), Offset = .65 });
        gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 25, 23, 31), Offset = 1 });
        var background = new Border { Background = gradient, CornerRadius = new CornerRadius(12) };
        Grid.SetRowSpan(background, 2);
        root.Children.Add(background);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(watermark, 1);
        root.Children.Add(watermark);
        var title = new Border
        {
            Height = 38, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new TextBlock { Text = Title, Margin = new Thickness(20, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center }
        };
        root.Children.Add(title);
        body.Children.Add(heading);
        body.Children.Add(details);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(exit);
        actions.Children.Add(launch);
        body.Children.Add(actions);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;
        SetTitleBar(title);

        launch.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 191, 39, 57));
        launch.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(255, 154, 28, 44));
        launch.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.White);
        exit.Click += (_, _) => answer?.TrySetResult(false);
        launch.Click += (_, _) => answer?.TrySetResult(true);
        var escape = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, args) => { args.Handled = true; answer?.TrySetResult(false); };
        root.KeyboardAccelerators.Add(escape);
        Closed += (_, _) => { closed = true; motion?.Stop(); answer?.TrySetResult(false); };
    }

    internal Task<bool> ShowWarning(string message, string action)
    {
        answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        heading.Text = action == "Запустить" ? "Программа занята" : "Подтвердите запуск";
        details.Text = message;
        launch.Content = action;
        Activate();
        if (body.IsLoaded) Animate();
        else body.Loaded += AnimateOnLoad;
        return answer.Task;
    }

    internal void Dismiss()
    {
        if (!closed) Close();
    }

    private void AnimateOnLoad(object sender, RoutedEventArgs args)
    {
        body.Loaded -= AnimateOnLoad;
        Animate();
    }

    private void Animate()
    {
        exit.Focus(FocusState.Programmatic);
        if (!new UISettings().AnimationsEnabled) return;
        motion?.Stop();
        var pulse = new DoubleAnimationUsingKeyFrames();
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = .12 });
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280)), Value = .32 });
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(850)), Value = .12 });
        Storyboard.SetTarget(pulse, watermark);
        Storyboard.SetTargetProperty(pulse, nameof(UIElement.Opacity));
        motion = new Storyboard();
        motion.Children.Add(pulse);
        motion.Begin();
    }
}
