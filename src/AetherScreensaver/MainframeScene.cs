using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AetherScreensaver;

internal sealed class MainframeScene : FrameworkElement, IDisposable
{
    private static readonly SolidColorBrush Background = Frozen(new SolidColorBrush(Color.FromRgb(3, 7, 16)));
    private static readonly SolidColorBrush Cyan = Frozen(new SolidColorBrush(Color.FromRgb(36, 255, 227)));
    private static readonly SolidColorBrush Magenta = Frozen(new SolidColorBrush(Color.FromRgb(255, 70, 224)));
    private static readonly Pen GridPen = Frozen(new Pen(Frozen(
        new SolidColorBrush(Color.FromArgb(80, 50, 100, 130))), 0.7));
    private static readonly Pen CyanPen = Frozen(new Pen(Cyan, 1.4));
    private static readonly Pen MagentaPen = Frozen(new Pen(Magenta, 1.2));
    private readonly BitmapSource? _logo;
    private bool _disposed;
    private long _frame;

    internal MainframeScene()
    {
        ClipToBounds = true;
        try
        {
            var stream = Application.GetResourceStream(new Uri(
                "/SystemCockpit;component/Assets/aether-logo.png", UriKind.Relative))?.Stream;
            if (stream is not null)
            {
                using (stream)
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 256;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    _logo = image;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UriFormatException or NotSupportedException)
        {
            Trace.TraceWarning("AETHER Bildschirmschoner-Vorschau: Logo konnte nicht geladen werden: {0}", ex);
        }
    }

    internal void Advance() => SetFrame(_frame + 1);

    internal void SetFrame(long frame)
    {
        if (_disposed || frame == _frame) return;
        _frame = Math.Max(0, frame);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var width = Math.Max(1, ActualWidth);
        var height = Math.Max(1, ActualHeight);
        drawing.DrawRectangle(Background, null, new Rect(0, 0, width, height));
        for (var x = width * .08; x < width; x += width * .12)
            drawing.DrawLine(GridPen, new Point(x, 0), new Point(x, height));
        for (var y = height * .12; y < height; y += height * .17)
            drawing.DrawLine(GridPen, new Point(0, y), new Point(width, y));

        var phase = (_frame % 240) / 240d;
        var x1 = width * phase;
        var x2 = width - x1;
        drawing.DrawLine(CyanPen, new Point(x1, height * .18), new Point(width * .50, height * .52));
        drawing.DrawLine(MagentaPen, new Point(x2, height * .82), new Point(width * .50, height * .52));
        if (_logo is null) return;
        var logoWidth = Math.Min(width * .45, 256);
        var logoHeight = logoWidth * _logo.PixelHeight / _logo.PixelWidth;
        drawing.DrawImage(_logo, new Rect((width - logoWidth) / 2, (height - logoHeight) / 2,
            logoWidth, logoHeight));
    }

    public void Dispose()
    {
        _disposed = true;
        InvalidateVisual();
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
