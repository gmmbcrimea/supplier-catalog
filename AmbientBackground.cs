using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace SupplierCatalog;

internal sealed class AmbientBackground : IDisposable
{
    internal static readonly (string Id, string Label)[] Options =
        [("off", "Выкл."), ("waves", "Волны"), ("dust", "Пыль"),
         ("circles", "Кружки"), ("geometry", "Геометрия")];

    public Canvas Surface { get; } = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly LinearGradientBrush gradient = new();
    private readonly RectangleGeometry bounds = new();
    private readonly Stopwatch time = new();
    private readonly List<Figure> figures = [];
    private DispatcherQueueTimer? timer;
    private string mode = "off";
    private bool animated;
    private Point pointerTarget;
    private Point pointerOffset;

    private sealed record Figure(Shape Shape, double X, double Y, double Phase, double Size);

    public AmbientBackground()
    {
        Surface.Background = gradient;
        Surface.Clip = bounds;
        Surface.SizeChanged += (_, args) =>
        {
            bounds.Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
            Draw();
        };
        Surface.Loaded += (_, _) => Start();
        Surface.Unloaded += (_, _) => timer?.Stop();
    }

    public void Apply(string choice, Color accent, bool dark)
    {
        choice = Options.Any(option => option.Id == choice) ? choice : "off";
        animated = new UISettings().AnimationsEnabled;
        gradient.GradientStops.Clear();
        gradient.GradientStops.Add(new GradientStop { Color = Tint(accent, dark ? (byte)76 : (byte)62), Offset = 0 });
        gradient.GradientStops.Add(new GradientStop { Color = Tint(accent, 24), Offset = .55 });
        gradient.GradientStops.Add(new GradientStop { Color = Tint(accent, 0), Offset = 1 });
        if (mode != choice)
        {
            mode = choice;
            figures.Clear();
            Surface.Children.Clear();
            time.Restart();
            if (mode != "off") Build(accent);
        }
        else
        {
            foreach (var figure in figures) Paint(figure.Shape, accent);
        }
        Surface.Visibility = mode == "off" ? Visibility.Collapsed : Visibility.Visible;
        Start();
        Draw();
    }

    private void Start()
    {
        if (!Surface.IsLoaded || mode == "off" || !animated)
        {
            timer?.Stop();
            return;
        }
        if (timer is null)
        {
            timer = Surface.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(33);
            timer.Tick += (_, _) => Draw();
        }
        timer.Start();
    }

    private void Build(Color accent)
    {
        var random = new Random(430);
        var count = mode switch { "waves" => 7, "dust" => 60, "circles" => 16, _ => 18 };
        for (var index = 0; index < count; index++)
        {
            Shape shape = mode switch
            {
                "waves" => new Polyline { StrokeThickness = 1.4 },
                "geometry" when index % 3 == 0 => new Polygon
                    { Points = new PointCollection { new Point(12, 0), new Point(24, 21), new Point(0, 21) }, Stretch = Stretch.Fill },
                "geometry" when index % 3 == 1 => new Rectangle(),
                _ => new Ellipse()
            };
            Paint(shape, accent);
            Surface.Children.Add(shape);
            figures.Add(new Figure(shape, random.NextDouble(), random.NextDouble(), random.NextDouble() * Math.Tau,
                random.NextDouble()));
        }
    }

    private void Paint(Shape shape, Color accent)
    {
        var highlight = Color.FromArgb(255, (byte)((accent.R + 255) / 2), (byte)((accent.G + 255) / 2),
            (byte)((accent.B + 255) / 2));
        shape.Stroke = new SolidColorBrush(Tint(highlight, 115));
        if (mode == "dust") shape.Fill = new SolidColorBrush(Tint(highlight, 156));
        if (mode is "geometry" or "circles") shape.Fill = new SolidColorBrush(Tint(accent, 35));
    }

    public void FollowPointer(double x, double y)
    {
        if (Surface.ActualWidth <= 0 || Surface.ActualHeight <= 0) return;
        FollowMotion(2 * x / Surface.ActualWidth - 1, 2 * y / Surface.ActualHeight - 1);
    }

    public void FollowMotion(double x, double y)
    {
        if (!animated || mode == "off") return;
        pointerTarget = new Point(9 * Math.Clamp(x, -1, 1), 7 * Math.Clamp(y, -1, 1));
    }

    public void ResetPointer() => pointerTarget = default;

    private void Draw()
    {
        var width = Surface.ActualWidth;
        var height = Surface.ActualHeight;
        if (mode == "off" || width <= 0 || height <= 0) return;
        var seconds = animated ? time.Elapsed.TotalSeconds : 0;
        pointerOffset = animated
            ? new Point(pointerOffset.X + (pointerTarget.X - pointerOffset.X) * .12,
                pointerOffset.Y + (pointerTarget.Y - pointerOffset.Y) * .12)
            : default;
        Surface.Opacity = animated ? Math.Min(1, seconds / .55) : 1;
        gradient.StartPoint = new Point(.12 + .1 * Math.Sin(seconds * .3) + pointerOffset.X / width, 0);
        gradient.EndPoint = new Point(.83, 1);
        for (var index = 0; index < figures.Count; index++)
        {
            var figure = figures[index];
            if (figure.Shape is Polyline line)
            {
                var points = new PointCollection();
                for (var step = 0; step <= 44; step++)
                {
                    var fraction = step / 44.0;
                    var phase = seconds * .72 + index * .29;
                    var shifted = fraction - pointerOffset.X / width;
                    var wave = Math.Sin(shifted * 6 + phase) * .10 + Math.Sin(shifted * 11 - phase) * .033;
                    points.Add(new Point(fraction * width, height * (.55 + index * .027 + wave) + pointerOffset.Y));
                }
                line.Points = points;
                continue;
            }
            var size = mode switch { "dust" => 1.5 + figure.Size * 3, "circles" => 18 + figure.Size * 58, _ => 14 + figure.Size * 42 };
            var x = (figure.X + .035 * Math.Sin(seconds * .56 + figure.Phase)) * width;
            var y = ((figure.Y + 1 - (seconds * (.012 + figure.Size * .02) % 1)) % 1) * height;
            figure.Shape.Width = figure.Shape.Height = size;
            figure.Shape.Opacity = .35 + .5 * (.5 + .5 * Math.Sin(seconds * .8 + figure.Phase));
            if (mode == "geometry")
            {
                figure.Shape.RenderTransformOrigin = new Point(.5, .5);
                if (figure.Shape.RenderTransform is not RotateTransform) figure.Shape.RenderTransform = new RotateTransform();
                ((RotateTransform)figure.Shape.RenderTransform).Angle = seconds * 12 + figure.Phase * 60;
            }
            Canvas.SetLeft(figure.Shape, x - size / 2 + pointerOffset.X);
            Canvas.SetTop(figure.Shape, y - size / 2 + pointerOffset.Y);
        }
    }

    private static Color Tint(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    public void Dispose() => timer?.Stop();
}
