using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CuktechTray;

namespace CuktechTrayLinux;

/// <summary>
/// 桌面上那一小条功率数字，对应 Windows 嵌在任务栏里的那块。
/// Linux 托盘图标大多是方的，装不下「65.0W」，所以数字放在这条可以拖走的小窗上。
/// </summary>
internal sealed class PillWindow : DarkWindow
{
    private readonly LinuxHost _host;
    private readonly TextBlock _text;
    private readonly Border _body;
    private bool _dragged;
    private PixelPoint _originPos;
    private PixelPoint _originPtr;

    public PillWindow(LinuxHost host) : base(borderless: true)
    {
        _host = host;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;

        _text = new TextBlock
        {
            Text = "--",
            FontFamily = Ui.Font,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Brush(Ui.Dim),
        };
        _body = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 22, 24, 28)),
            BorderBrush = Ui.Brush(Ui.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 3),
            Child = _text,
        };
        Content = _body;
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        Opened += (_, _) => PlaceIfNeeded();
    }

    public void Apply(string text, System.Drawing.Color color)
    {
        _text.Text = text;
        _text.Foreground = Ui.Brush(Ui.FromDrawing(color));
    }

    private void PlaceIfNeeded()
    {
        if (_host.Settings.LinuxPillX != int.MinValue)
        {
            Position = new PixelPoint(_host.Settings.LinuxPillX, _host.Settings.LinuxPillY);
            return;
        }
        var area = Screens.ScreenFromWindow(this)?.WorkingArea ?? Screens.Primary?.WorkingArea;
        if (area is null) return;
        int w = Math.Max(72, (int)Bounds.Width);
        Position = new PixelPoint(area.Value.Right - w - 16, area.Value.Y + 12);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragged = false;
        _originPos = Position;
        _originPtr = this.PointToScreen(e.GetPosition(this));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Pointer.Captured != this) return;
        var now = this.PointToScreen(e.GetPosition(this));
        int dx = now.X - _originPtr.X;
        int dy = now.Y - _originPtr.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 4) _dragged = true;
        if (!_dragged) return;
        Position = new PixelPoint(_originPos.X + dx, _originPos.Y + dy);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_dragged)
        {
            _host.Settings.LinuxPillX = Position.X;
            _host.Settings.LinuxPillY = Position.Y;
            _host.SaveSoon();
            return;
        }
        _host.TogglePanel();
    }
}
