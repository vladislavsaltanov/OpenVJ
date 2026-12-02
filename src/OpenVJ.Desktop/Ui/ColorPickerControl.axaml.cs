using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Self-contained zero-dependency HSV/HEX/Alpha color picker with quick swatches for <see cref="ParamType.Color"/>.
/// Preserves internal HSV state when the external RGB is black/gray so dragging Hue never snaps back to red.
/// </summary>
public sealed partial class ColorPickerControl : UserControl
{
    public static readonly StyledProperty<float> ColorRProperty =
        AvaloniaProperty.Register<ColorPickerControl, float>(nameof(ColorR), 0f,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<float> ColorGProperty =
        AvaloniaProperty.Register<ColorPickerControl, float>(nameof(ColorG), 0f,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<float> ColorBProperty =
        AvaloniaProperty.Register<ColorPickerControl, float>(nameof(ColorB), 0f,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<float> ColorAProperty =
        AvaloniaProperty.Register<ColorPickerControl, float>(nameof(ColorA), 1f,
            defaultBindingMode: BindingMode.TwoWay);

    private enum DragMode { None, Sv, Hue, Alpha }

    private DragMode _drag;
    private double _hue;
    private double _sat;
    private double _val;
    private double _alpha = 1d;
    private float _syncedR;
    private float _syncedG;
    private float _syncedB;
    private float _syncedA = 1f;
    private bool _initialized;
    private bool _pushing;
    private bool _updatingHex;

    public ColorPickerControl()
    {
        InitializeComponent();

        SvArea.PointerPressed += OnSvPressed;
        HueArea.PointerPressed += OnHuePressed;
        AlphaArea.PointerPressed += OnAlphaPressed;
        SvArea.SizeChanged += (_, _) => RefreshThumbs();
        HueArea.SizeChanged += (_, _) => RefreshThumbs();
        AlphaArea.SizeChanged += (_, _) => RefreshThumbs();

        PointerMoved += OnPickerPointerMoved;
        PointerReleased += OnPickerPointerReleased;
        PointerCaptureLost += (_, _) => _drag = DragMode.None;

        HexBox.KeyDown += OnHexKeyDown;
        HexBox.LostFocus += OnHexLostFocus;
        HexBox.TextChanged += OnHexTextChanged;

        SyncFromExternal(ColorR, ColorG, ColorB, ColorA);
    }

    public float ColorR
    {
        get => GetValue(ColorRProperty);
        set => SetValue(ColorRProperty, value);
    }

    public float ColorG
    {
        get => GetValue(ColorGProperty);
        set => SetValue(ColorGProperty, value);
    }

    public float ColorB
    {
        get => GetValue(ColorBProperty);
        set => SetValue(ColorBProperty, value);
    }

    public float ColorA
    {
        get => GetValue(ColorAProperty);
        set => SetValue(ColorAProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_pushing)
            return;

        if (change.Property == ColorRProperty
            || change.Property == ColorGProperty
            || change.Property == ColorBProperty
            || change.Property == ColorAProperty)
        {
            SyncFromExternal(ColorR, ColorG, ColorB, ColorA);
        }
    }

    private void SyncFromExternal(float r, float g, float b, float a)
    {
        float cr = Math.Clamp(r, 0f, 1f);
        float cg = Math.Clamp(g, 0f, 1f);
        float cb = Math.Clamp(b, 0f, 1f);
        float ca = Math.Clamp(a, 0f, 1f);

        bool rgbChanged = MathF.Abs(cr - _syncedR) > 1e-4f
            || MathF.Abs(cg - _syncedG) > 1e-4f
            || MathF.Abs(cb - _syncedB) > 1e-4f;
        bool alphaChanged = MathF.Abs(ca - _syncedA) > 1e-4f;
        if (_initialized && !rgbChanged && !alphaChanged)
            return;

        _initialized = true;
        if (rgbChanged)
            (_hue, _sat, _val) = ColorMath.RgbToHsv(cr, cg, cb, _hue);
        _alpha = ca;
        _syncedR = cr;
        _syncedG = cg;
        _syncedB = cb;
        _syncedA = ca;
        RefreshVisuals();
    }

    private void PushHsvAlpha()
    {
        (float r, float g, float b) = ColorMath.HsvToRgb(_hue, _sat, _val);
        float a = (float)_alpha;
        PushRgba(r, g, b, a);
    }

    private void PushRgba(float r, float g, float b, float a)
    {
        _syncedR = r;
        _syncedG = g;
        _syncedB = b;
        _syncedA = a;
        _pushing = true;
        try
        {
            SetCurrentValue(ColorRProperty, r);
            SetCurrentValue(ColorGProperty, g);
            SetCurrentValue(ColorBProperty, b);
            SetCurrentValue(ColorAProperty, a);
        }
        finally
        {
            _pushing = false;
        }

        RefreshVisuals();
    }

    private void RefreshVisuals()
    {
        (float hr, float hg, float hb) = ColorMath.HsvToRgb(_hue, 1d, 1d);
        SvHueLayer.Background = new SolidColorBrush(Color.FromRgb(ToByte(hr), ToByte(hg), ToByte(hb)));

        byte pr = ToByte(_syncedR);
        byte pg = ToByte(_syncedG);
        byte pb = ToByte(_syncedB);
        byte pa = ToByte(_syncedA);
        PreviewSwatch.Background = new SolidColorBrush(Color.FromArgb(pa, pr, pg, pb));

        AlphaGradient.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, pr, pg, pb), 0),
                new GradientStop(Color.FromArgb(255, pr, pg, pb), 1),
            },
        };

        if (!HexBox.IsFocused)
        {
            _updatingHex = true;
            HexBox.Text = ColorMath.FormatHex(_syncedR, _syncedG, _syncedB, _syncedA);
            _updatingHex = false;
        }

        RefreshThumbs();
    }

    private void RefreshThumbs()
    {
        double svW = SvArea.Bounds.Width;
        double svH = SvArea.Bounds.Height;
        if (svW > 0 && svH > 0)
        {
            Canvas.SetLeft(SvThumb, Math.Clamp(_sat * svW - 5d, -5d, svW - 5d));
            Canvas.SetTop(SvThumb, Math.Clamp((1d - _val) * svH - 5d, -5d, svH - 5d));
        }

        double hueW = HueArea.Bounds.Width;
        if (hueW > 0)
            Canvas.SetLeft(HueThumb, Math.Clamp((_hue / 360d) * hueW - 2d, 0d, Math.Max(0d, hueW - 4d)));

        double alphaW = AlphaArea.Bounds.Width;
        if (alphaW > 0)
            Canvas.SetLeft(AlphaThumb, Math.Clamp(_alpha * alphaW - 2d, 0d, Math.Max(0d, alphaW - 4d)));
    }

    private void OnSvPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SvArea).Properties.IsLeftButtonPressed)
            return;

        _drag = DragMode.Sv;
        e.Pointer.Capture(this);
        ApplySvPointer(e.GetPosition(SvArea));
        e.Handled = true;
    }

    private void OnHuePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(HueArea).Properties.IsLeftButtonPressed)
            return;

        _drag = DragMode.Hue;
        e.Pointer.Capture(this);
        ApplyHuePointer(e.GetPosition(HueArea));
        e.Handled = true;
    }

    private void OnAlphaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(AlphaArea).Properties.IsLeftButtonPressed)
            return;

        _drag = DragMode.Alpha;
        e.Pointer.Capture(this);
        ApplyAlphaPointer(e.GetPosition(AlphaArea));
        e.Handled = true;
    }

    private void OnPickerPointerMoved(object? sender, PointerEventArgs e)
    {
        switch (_drag)
        {
            case DragMode.Sv:
                ApplySvPointer(e.GetPosition(SvArea));
                e.Handled = true;
                break;
            case DragMode.Hue:
                ApplyHuePointer(e.GetPosition(HueArea));
                e.Handled = true;
                break;
            case DragMode.Alpha:
                ApplyAlphaPointer(e.GetPosition(AlphaArea));
                e.Handled = true;
                break;
        }
    }

    private void OnPickerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag == DragMode.None)
            return;

        _drag = DragMode.None;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void ApplySvPointer(Point p)
    {
        double w = Math.Max(1d, SvArea.Bounds.Width);
        double h = Math.Max(1d, SvArea.Bounds.Height);
        _sat = Math.Clamp(p.X / w, 0d, 1d);
        _val = Math.Clamp(1d - p.Y / h, 0d, 1d);
        PushHsvAlpha();
    }

    private void ApplyHuePointer(Point p)
    {
        double w = Math.Max(1d, HueArea.Bounds.Width);
        _hue = Math.Clamp(p.X / w, 0d, 1d) * 360d;
        PushHsvAlpha();
    }

    private void ApplyAlphaPointer(Point p)
    {
        double w = Math.Max(1d, AlphaArea.Bounds.Width);
        _alpha = Math.Clamp(p.X / w, 0d, 1d);
        PushHsvAlpha();
    }

    private void OnSwatchClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex })
            return;
        if (!ColorMath.TryParseColor(hex, out float r, out float g, out float b, out float a))
            return;

        (_hue, _sat, _val) = ColorMath.RgbToHsv(r, g, b, _hue);
        _alpha = a;
        PushRgba(r, g, b, a);
    }

    private void OnHexTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingHex || !HexBox.IsFocused)
            return;

        string text = HexBox.Text?.Trim() ?? string.Empty;
        if ((text.Length is 7 or 9) && text.StartsWith('#')
            && ColorMath.TryParseColor(text, out float r, out float g, out float b, out float a))
        {
            (_hue, _sat, _val) = ColorMath.RgbToHsv(r, g, b, _hue);
            _alpha = a;
            PushRgba(r, g, b, a);
        }
    }

    private void OnHexKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        CommitHexText();
        e.Handled = true;
    }

    private void OnHexLostFocus(object? sender, RoutedEventArgs e) => CommitHexText();

    private void CommitHexText()
    {
        if (ColorMath.TryParseColor(HexBox.Text, out float r, out float g, out float b, out float a))
        {
            (_hue, _sat, _val) = ColorMath.RgbToHsv(r, g, b, _hue);
            _alpha = a;
            PushRgba(r, g, b, a);
        }

        _updatingHex = true;
        HexBox.Text = ColorMath.FormatHex(_syncedR, _syncedG, _syncedB, _syncedA);
        _updatingHex = false;
    }

    private static byte ToByte(float component)
        => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(component, 0f, 1f) * 255f), 0, 255);
}
