using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ChaffSplitter.Helpers;

namespace ChaffSplitter.Controls;

public sealed class ColorWheelControl : FrameworkElement
{
    private const int BitmapSize = 220;
    private WriteableBitmap? _wheelBitmap;
    private double _renderedValue = -1;

    private double _hue;
    private double _saturation;
    private double _value = 1.0;
    private bool _suppressSync;
    private bool _isDragging;

    public static readonly DependencyProperty SelectedColorProperty =
        DependencyProperty.Register(
            nameof(SelectedColor),
            typeof(Color),
            typeof(ColorWheelControl),
            new FrameworkPropertyMetadata(
                Colors.Cyan,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                OnSelectedColorChanged));

    public static readonly DependencyProperty BrightnessProperty =
        DependencyProperty.Register(
            nameof(Brightness),
            typeof(double),
            typeof(ColorWheelControl),
            new FrameworkPropertyMetadata(
                1.0,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                OnBrightnessChanged));

    public Color SelectedColor
    {
        get => (Color)GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    public double Brightness
    {
        get => (double)GetValue(BrightnessProperty);
        set => SetValue(BrightnessProperty, value);
    }

    public event EventHandler<Color>? ColorPicked;

    public ColorWheelControl()
    {
        Width = 170;
        Height = 170;
        Cursor = Cursors.Cross;
        ClipToBounds = false;
    }

    private static void OnSelectedColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ColorWheelControl ctrl && !ctrl._suppressSync && e.NewValue is Color c)
        {
            ColorHelpers.RgbToHsv(c, out ctrl._hue, out ctrl._saturation, out ctrl._value);
            ctrl._suppressSync = true;
            ctrl.Brightness = ctrl._value;
            ctrl._suppressSync = false;
            ctrl.InvalidateVisual();
        }
    }

    private static void OnBrightnessChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ColorWheelControl ctrl && !ctrl._suppressSync && e.NewValue is double v)
        {
            ctrl._value = Math.Clamp(v, 0.02, 1.0);
            ctrl.PushHsvToColor();
            ctrl.InvalidateVisual();
        }
    }

    private void PushHsvToColor()
    {
        _suppressSync = true;
        var c = ColorHelpers.HsvToRgb(_hue, _saturation, _value);
        SelectedColor = c;
        Brightness = _value;
        _suppressSync = false;
        ColorPicked?.Invoke(this, c);
    }

    private void EnsureBitmap()
    {
        double v = Math.Clamp(_value, 0.08, 1.0);
        if (_wheelBitmap != null && Math.Abs(_renderedValue - v) < 0.015)
            return;

        _wheelBitmap ??= new WriteableBitmap(BitmapSize, BitmapSize, 96, 96, PixelFormats.Bgra32, null);
        _renderedValue = v;

        int stride = BitmapSize * 4;
        byte[] pixels = new byte[BitmapSize * stride];
        double radius = BitmapSize / 2.0 - 2.0;
        double cx = BitmapSize / 2.0;
        double cy = BitmapSize / 2.0;

        for (int y = 0; y < BitmapSize; y++)
        {
            double dy = y - cy;
            for (int x = 0; x < BitmapSize; x++)
            {
                double dx = x - cx;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                int idx = y * stride + x * 4;

                if (dist <= radius + 1.0)
                {
                    double sat = Math.Clamp(dist / radius, 0.0, 1.0);
                    double angle = Math.Atan2(dy, dx) * (180.0 / Math.PI);
                    if (angle < 0) angle += 360.0;

                    var rgb = ColorHelpers.HsvToRgb(angle, sat, v);
                    double edgeAlpha = dist > radius ? Math.Clamp(1.0 - (dist - radius), 0.0, 1.0) : 1.0;

                    pixels[idx + 0] = rgb.B;
                    pixels[idx + 1] = rgb.G;
                    pixels[idx + 2] = rgb.R;
                    pixels[idx + 3] = (byte)Math.Round(edgeAlpha * 255);
                }
            }
        }

        _wheelBitmap.WritePixels(new Int32Rect(0, 0, BitmapSize, BitmapSize), pixels, stride, 0);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        EnsureBitmap();

        double size = Math.Min(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        if (size <= 10 || _wheelBitmap == null)
            return;

        double ox = ((ActualWidth > 0 ? ActualWidth : Width) - size) / 2.0;
        double oy = ((ActualHeight > 0 ? ActualHeight : Height) - size) / 2.0;
        var rect = new Rect(ox, oy, size, size);

        dc.DrawImage(_wheelBitmap, rect);

        double radius = (size / 2.0) - 2.0;
        var center = new Point(ox + size / 2.0, oy + size / 2.0);
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1.2), center, radius, radius);

        // Draw current HSV thumb
        double rad = _hue * (Math.PI / 180.0);
        double dist = Math.Clamp(_saturation, 0.0, 1.0) * radius;
        var thumbPos = new Point(center.X + Math.Cos(rad) * dist, center.Y + Math.Sin(rad) * dist);

        dc.DrawEllipse(
            new SolidColorBrush(SelectedColor),
            new Pen(Brushes.Black, 2.5),
            thumbPos, 7.5, 7.5);
        dc.DrawEllipse(
            null,
            new Pen(Brushes.White, 1.5),
            thumbPos, 7.5, 7.5);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _isDragging = true;
        CaptureMouse();
        UpdateFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateFromPoint(e.GetPosition(this));
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void UpdateFromPoint(Point pt)
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        double size = Math.Min(w, h);
        double cx = w / 2.0;
        double cy = h / 2.0;
        double radius = (size / 2.0) - 2.0;
        if (radius <= 1) return;

        double dx = pt.X - cx;
        double dy = pt.Y - cy;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        double angle = Math.Atan2(dy, dx) * (180.0 / Math.PI);
        if (angle < 0) angle += 360.0;

        _hue = angle;
        _saturation = Math.Clamp(dist / radius, 0.0, 1.0);
        if (_value < 0.08) _value = 1.0;

        PushHsvToColor();
        InvalidateVisual();
    }
}
