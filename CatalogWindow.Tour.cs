using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private sealed record TourStep(FrameworkElement Target, string Title, string Message);
    private readonly List<TourStep> tourSteps = [];
    private Canvas? tourOverlay;

    private void AddTourStep(FrameworkElement target, string title, string message) =>
        tourSteps.Add(new TourStep(target, title, message));

    private List<TourStep> StepsInVisualOrder()
    {
        var candidates = tourSteps
            .Where(step => step.Target.IsLoaded && step.Target.Visibility == Visibility.Visible &&
                step.Target.ActualWidth > 0 && step.Target.ActualHeight > 0)
            .Select(step => (Step: step, Bounds: step.Target.TransformToVisual(root).TransformBounds(
                new Rect(0, 0, step.Target.ActualWidth, step.Target.ActualHeight))))
            .OrderBy(item => item.Bounds.Top);
        var ordered = new List<TourStep>();
        var row = new List<(TourStep Step, Rect Bounds)>();
        var rowBottom = double.PositiveInfinity;
        foreach (var item in candidates)
        {
            // Controls in the same row can have different vertical alignment, as with the link field and its icons.
            if (item.Bounds.Top >= rowBottom)
            {
                ordered.AddRange(row.OrderBy(cell => cell.Bounds.Left).Select(cell => cell.Step));
                row.Clear();
                rowBottom = double.PositiveInfinity;
            }
            row.Add(item);
            rowBottom = Math.Min(rowBottom, item.Bounds.Bottom);
        }
        ordered.AddRange(row.OrderBy(cell => cell.Bounds.Left).Select(cell => cell.Step));
        return ordered;
    }

    private void StartTour()
    {
        if (tourOverlay is not null || root.XamlRoot is null || !ReferenceEquals(scroll.Content, page) || tourSteps.Count == 0) return;
        scroll.ChangeView(null, 0, null, true);
        root.UpdateLayout();
        var steps = StepsInVisualOrder();
        if (steps.Count == 0) return;
        if (!preferences.TourSeenHere)
        {
            try { preferences.MarkTourSeen(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Show("Не удалось сохранить состояние обучения. " + ex.Message, InfoBarSeverity.Warning);
            }
        }

        var dark = root.ActualTheme == ElementTheme.Dark;
        var background = dark ? Color.FromArgb(255, 38, 42, 48) : Color.FromArgb(255, 249, 250, 253);
        var animations = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        var overlay = new Canvas { Opacity = 0, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        var wholeWindow = new RectangleGeometry();
        var opening = new RectangleGeometry();
        var mask = new GeometryGroup { FillRule = FillRule.EvenOdd };
        mask.Children.Add(wholeWindow);
        mask.Children.Add(opening);
        overlay.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = mask, Fill = new SolidColorBrush(Color.FromArgb(103, 0, 0, 0))
        });
        var highlight = new Border
        {
            BorderBrush = AccentBrush(AccentPalette.Find(preferences.Accent)),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8)
        };
        overlay.Children.Add(highlight);

        var title = new TextBlock { FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var count = new TextBlock { FontSize = 11, Opacity = .7, VerticalAlignment = VerticalAlignment.Center };
        var skip = new Button { Content = "Пропустить", CornerRadius = new CornerRadius(6) };
        var back = new Button { Content = "Назад", CornerRadius = new CornerRadius(6) };
        var next = new Button { Content = "Далее", CornerRadius = new CornerRadius(6) };
        var buttons = Row(count, skip, back, next);
        buttons.Spacing = 6;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(title);
        content.Children.Add(message);
        content.Children.Add(buttons);
        var tip = new Border
        {
            Opacity = 0,
            Padding = new Thickness(12), CornerRadius = new CornerRadius(9), Child = content,
            Background = new SolidColorBrush(background),
            BorderBrush = new SolidColorBrush(Color.FromArgb(115, 128, 128, 128)), BorderThickness = new Thickness(1)
        };
        var popup = new Popup { XamlRoot = root.XamlRoot, ShouldConstrainToRootBounds = false, Child = tip };
        overlay.Children.Add(popup);
        Grid.SetRowSpan(overlay, 3);
        tourOverlay = overlay;
        root.Children.Add(overlay);
        var step = 0;
        var moving = false;
        var closing = false;
        Rect focus = default;
        Point tipPosition = default;

        (Rect Focus, Point Tip) TargetPosition()
        {
            var width = overlay.ActualWidth;
            var height = overlay.ActualHeight;
            if (width <= 0 || height <= 0) return default;
            var target = steps[step].Target;
            var bounds = target.TransformToVisual(overlay).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            var left = Math.Clamp(bounds.Left - 4, 0, width);
            var right = Math.Clamp(bounds.Right + 4, left, width);
            var top = Math.Clamp(bounds.Top - 4, 0, height);
            var bottom = Math.Clamp(bounds.Bottom + 4, top, height);
            var scale = root.XamlRoot.RasterizationScale;
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var origin = AppWindow.Position;
            var minX = (work.X - origin.X) / scale;
            var maxX = (work.X + work.Width - origin.X) / scale;
            var minY = (work.Y - origin.Y) / scale;
            var maxY = (work.Y + work.Height - origin.Y) / scale;
            const double gap = 12;
            var sideSpace = Math.Max(maxX - width - gap, -minX - gap);
            var tipWidth = Math.Clamp(sideSpace, 275, 360);
            tip.Width = tipWidth;
            tip.Measure(new Size(tipWidth, double.PositiveInfinity));
            var tipHeight = tip.DesiredSize.Height;
            double x, y;
            if (maxX - width >= tipWidth + gap || -minX >= tipWidth + gap)
            {
                x = maxX - width >= tipWidth + gap ? width + gap : -tipWidth - gap;
                y = Math.Clamp(top - 10, minY, Math.Max(minY, maxY - tipHeight));
            }
            else
            {
                x = Math.Clamp(left, minX, Math.Max(minX, maxX - tipWidth));
                y = maxY - height >= tipHeight + gap ? height + gap : -tipHeight - gap;
                y = Math.Clamp(y, minY, Math.Max(minY, maxY - tipHeight));
            }
            return (new Rect(left, top, right - left, bottom - top), new Point(x, y));
        }

        void Draw(Rect area, Point position)
        {
            focus = area;
            tipPosition = position;
            var width = overlay.ActualWidth;
            var height = overlay.ActualHeight;
            var left = Math.Clamp(area.Left, 0, width);
            var right = Math.Clamp(area.Right, left, width);
            var top = Math.Clamp(area.Top, 0, height);
            var bottom = Math.Clamp(area.Bottom, top, height);
            wholeWindow.Rect = new Rect(0, 0, width, height);
            opening.Rect = new Rect(left, top, right - left, bottom - top);
            Place(highlight, left, top, right - left, bottom - top);
            popup.HorizontalOffset = position.X;
            popup.VerticalOffset = position.Y;
        }

        void Position()
        {
            if (moving || closing || tourOverlay != overlay) return;
            var target = TargetPosition();
            Draw(target.Focus, target.Tip);
        }

        void DisplayStep()
        {
            var current = steps[step];
            title.Text = current.Title;
            message.Text = current.Message;
            count.Text = $"{step + 1} / {steps.Count}";
            back.IsEnabled = step > 0;
            next.Content = step == steps.Count - 1 ? "Готово" : "Далее";
        }

        async Task MoveTo(int index)
        {
            if (moving || closing) return;
            moving = true;
            var from = focus;
            var fromTip = tipPosition;
            step = index;
            DisplayStep();
            var to = TargetPosition();
            if (animations)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (elapsed.ElapsedMilliseconds < 235 && !closing)
                {
                    var fraction = elapsed.Elapsed.TotalMilliseconds / 235;
                    var eased = fraction * fraction * (3 - 2 * fraction);
                    Draw(new Rect(Mix(from.X, to.Focus.X, eased), Mix(from.Y, to.Focus.Y, eased),
                        Mix(from.Width, to.Focus.Width, eased), Mix(from.Height, to.Focus.Height, eased)),
                        new Point(Mix(fromTip.X, to.Tip.X, eased), Mix(fromTip.Y, to.Tip.Y, eased)));
                    tip.Opacity = .75 + .25 * Math.Abs(2 * fraction - 1);
                    await Task.Delay(16);
                }
            }
            moving = false;
            if (closing) return;
            tip.Opacity = 1;
            Position();
            next.Focus(FocusState.Programmatic);
        }

        async Task Finish()
        {
            if (tourOverlay != overlay || closing) return;
            closing = true;
            await Task.WhenAll(Fade(overlay, overlay.Opacity, 0, 210), Fade(tip, tip.Opacity, 0, 210));
            popup.IsOpen = false;
            AppWindow.Changed -= OnWindowChanged;
            root.Children.Remove(overlay);
            tourOverlay = null;
        }

        overlay.SizeChanged += (_, _) => Position();
        void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPositionChange) Position();
        }
        AppWindow.Changed += OnWindowChanged;
        tip.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape) return;
            _ = Finish();
            args.Handled = true;
        };
        skip.Click += async (_, _) => await Finish();
        back.Click += async (_, _) => { if (step > 0) await MoveTo(step - 1); };
        next.Click += async (_, _) =>
        {
            if (moving || closing) return;
            if (step + 1 == steps.Count) await Finish();
            else await MoveTo(step + 1);
        };
        DisplayStep();
        DispatcherQueue.TryEnqueue(async () =>
        {
            Position();
            if (animations) await Task.Delay(125);
            if (closing) return;
            popup.IsOpen = true;
            await Task.WhenAll(Fade(overlay, 0, 1, 260), Fade(tip, 0, 1, 260));
            if (!closing) next.Focus(FocusState.Programmatic);
        });
    }

    private static double Mix(double from, double to, double progress) => from + (to - from) * progress;

    private static void Place(FrameworkElement element, double x, double y, double width, double height)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        element.Width = width;
        element.Height = height;
    }
}
