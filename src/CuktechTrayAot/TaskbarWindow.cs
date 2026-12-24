using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CuktechTray;

/// <summary>任务栏数字的摆位方式。0.5.4 起由菜单直接选，不再只能靠拖。</summary>
internal enum TaskbarPlace { Auto, Center, Right, Custom }

/// <summary>
/// 任务栏里那一小块功率文字（NativeAOT 版）。
///
/// 窗口是 WS_EX_LAYERED，每帧把一张 32 位 ARGB 位图交给 UpdateLayeredWindow，背景 alpha 全 0 ——
/// 任务栏上只剩一行抗锯齿的数字，没有底色方块，也不会留残影。窗口 IsParent 到 Shell_TrayWnd，
/// 任务栏移到哪它跟到哪。
///
/// 0.5.4（issue #7「无法调到右边显示」）：
///   1. 位置四档：auto（开始按钮左边）/ center（屏幕正中）/ right（靠托盘左边）/ custom（自定义左边距）；
///   2. 大小四档：小 / 中 / 大 / 自定义宽度，字号跟着宽度走；
///   3. 每次重排都把窗口提到兄弟窗口最前 —— 以前挂上去之后再没动过 z 序，
///      拖到托盘区会被 TrayNotifyWnd 整块盖住，看着就是「挪不过去」；
///   4. 捕获被抢走时（WM_CAPTURECHANGED）收尾，不再卡在「拖动中」.
///
/// 0.6.4（issue #13「≥10W 时结尾的 W 不见了」）：
///   字体从 GraphicsUnit.Point 换成 GraphicsUnit.Pixel（见 FontPx / CreateFont），
///   超宽时按测得宽度等比缩字号（见 FitFontPx），高 DPI 屏与多台长串都不会再丢尾部字符。
/// </summary>
internal sealed class TaskbarWindow : WinBase
{
    internal const int BaseWidthDip = 84;
    internal const double BaseFontPt = 11.0;
    internal const int MinWidthDip = 56;
    internal const int MaxWidthDip = 160;
    private const int GapDip = 8;
    private const int TickMs = 500;
    private const int DragThreshold = 4;
    private static readonly UIntPtr TimerId = new(1);

    private readonly Settings _settings;
    private readonly Action _onOpen;

    /// <summary>当前显示的那串字（单台是「32.2W」，多台是「20.1/32.2W」）。</summary>
    private string _text = "--";
    private Color _color = WattStyle.Dim;
    private IntPtr _parent = IntPtr.Zero;
    private int _lastDockError;
    private int _failStreak;
    private DateTime _nextRetry = DateTime.MinValue;

    private double _scale = 1.0;
    private bool _dragging;
    private bool _dragMoved;
    private int _dragCursorX;
    private int _dragOriginX;

    internal TaskbarWindow(Settings settings, Action onOpen)
    {
        _settings = settings;
        _onOpen = onOpen;

        int w = (int)Math.Round(WidthDip * 1.25);
        CreateWin(Math.Max(60, w), 60,
            Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED,
            Native.WS_POPUP, IntPtr.Zero, "taskbar");
        if (!IsValid)
        {
            LogSink.Write("[taskbar] 建窗失败 err=" + Marshal.GetLastWin32Error());
            return;
        }

        bool ok = DockToTaskbar();
        LogSink.Write("[taskbar] dock ok=" + ok + " parent=0x" + _parent.ToInt64().ToString("X") +
                      (ok ? "" : " err=" + _lastDockError));

        Native.SetTimer(Hwnd, TimerId, TickMs, IntPtr.Zero);
    }

    // ---------------- 配置视图 ----------------

    internal TaskbarPlace Place => ParsePlace(_settings.TaskbarPlace);

    /// <summary>当前宽度（dip），始终落在 56..160 之间。多台那串更长，宽度跟着字撑开。</summary>
    internal int WidthDip => ClampWidth(Math.Max(_settings.TaskbarWidthDip, AutoWidthDip(_text)));

    /// <summary>
    /// 按字数估个够用的宽度：单台「32.2W」6 个字正好是 84，跟 BaseWidthDip 对齐；
    /// 多台「20.1/32.2W」10 个字 → 140，三台顶到上限 160。
    /// </summary>
    internal static int AutoWidthDip(string text)
        => text.Length <= 6 ? 0 : (int)Math.Ceiling(text.Length * (double)BaseWidthDip / 6.0);

    /// <summary>字号跟着宽度走：宽 84 时 11 号，宽 160 时约 21 号。</summary>
    internal double FontPt => BaseFontPt * WidthDip / BaseWidthDip;

    internal static TaskbarPlace ParsePlace(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "center" => TaskbarPlace.Center,
        "right" => TaskbarPlace.Right,
        "custom" => TaskbarPlace.Custom,
        _ => TaskbarPlace.Auto,
    };

    internal static string PlaceKey(TaskbarPlace p) => p switch
    {
        TaskbarPlace.Center => "center",
        TaskbarPlace.Right => "right",
        TaskbarPlace.Custom => "custom",
        _ => "auto",
    };

    internal static int ClampWidth(double dip)
    {
        if (double.IsNaN(dip) || dip <= 0) return BaseWidthDip;
        return (int)Math.Round(Math.Clamp(dip, MinWidthDip, MaxWidthDip));
    }

    /// <summary>
    /// 位置算式（纯函数，--probe-taskbar 直接调它自检）。
    /// 坐标都是「相对任务栏左沿」，-1 表示这个参照物没找到。
    /// </summary>
    internal static int PlaceX(TaskbarPlace place, int tbW, int w, int gap,
                               int startLeft, int startRight, int trayLeft,
                               double customDip, double scale)
    {
        int x = place switch
        {
            TaskbarPlace.Center => (tbW - w) / 2,
            TaskbarPlace.Right => trayLeft >= 0 ? trayLeft - w - gap : tbW - w - gap,
            TaskbarPlace.Custom => (int)Math.Round(Math.Max(0, customDip) * scale),
            _ => AutoX(tbW, w, gap, startLeft, startRight),
        };
        if (x < 0) x = 0;
        int hi = Math.Max(0, tbW - w);
        if (x > hi) x = hi;
        return x;
    }

    /// <summary>自动位置：开始按钮左边；左边放不下就它右边；连开始按钮都找不到就贴任务栏最左。</summary>
    private static int AutoX(int tbW, int w, int gap, int startLeft, int startRight)
    {
        int x = gap;
        if (startLeft >= 0)
        {
            int leftOfStart = startLeft - gap - w;
            x = leftOfStart >= gap ? leftOfStart : Math.Min(Math.Max(0, tbW - w), startRight + gap);
        }
        return x;
    }

    /// <summary>菜单里选了一个位置档。</summary>
    internal void SetPlace(TaskbarPlace place)
    {
        if (place == TaskbarPlace.Custom && _settings.TaskbarLeftDip < 0)
        {
            // 第一次切到「自定义」：用当前实际位置当起点，免得数字突然跳到最左
            int x = CurrentX();
            _settings.TaskbarLeftDip = Math.Round(_scale > 0 ? x / _scale : x, 2);
        }
        _settings.TaskbarPlace = PlaceKey(place);
        _settings.Save();
        Reposition(true);
        LogSink.Write("[taskbar] place=" + _settings.TaskbarPlace + " dip=" + _settings.TaskbarLeftDip.ToString("F2"));
    }

    /// <summary>用户输入了一个左边距（dip），直接进自定义档。</summary>
    internal void SetCustomLeft(double dip)
    {
        _settings.TaskbarLeftDip = Math.Round(Math.Max(0, dip), 2);
        _settings.TaskbarPlace = PlaceKey(TaskbarPlace.Custom);
        _settings.Save();
        Reposition(true);
        LogSink.Write("[taskbar] 自定义左边距 dip=" + _settings.TaskbarLeftDip.ToString("F2"));
    }

    /// <summary>用户输入了一个宽度（dip）。字号会自动跟着变。</summary>
    internal void SetWidthDip(double dip)
    {
        _settings.TaskbarWidthDip = ClampWidth(dip);
        _settings.Save();
        Reposition(true);
        LogSink.Write("[taskbar] 宽度 dip=" + _settings.TaskbarWidthDip + " font=" + FontPt.ToString("F1"));
    }

    /// <summary>菜单状态行用的一句话：现在贴哪、多宽、实际在第几像素。</summary>
    internal string Describe()
    {
        string place = Place switch
        {
            TaskbarPlace.Center => "屏幕正中",
            TaskbarPlace.Right => "靠托盘左边",
            TaskbarPlace.Custom => "自定义左边距",
            _ => "贴开始菜单左边",
        };
        string where = "";
        if (_parent != IntPtr.Zero && Native.IsWindow(_parent))
        {
            int x = CurrentX();
            double sc = _scale > 0 ? _scale : 1.0;
            where = " · x=" + x + "px（" + (int)Math.Round(x / sc) + " dip）";
        }
        return "现在：" + place + " · 宽 " + WidthDip + where;
    }

    /// <summary>
    /// 自定义左边距的可用范围（dip）：0 到「任务栏宽减数字宽」。
    /// 任务栏还没挂上时给一个宽裕的默认上限，别让输入窗口报错。
    /// </summary>
    internal (int Min, int Max) PlaceLimits()
    {
        if (_parent == IntPtr.Zero || !Native.IsWindow(_parent)) return (0, 1200);
        if (!Native.GetWindowRect(_parent, out var tb)) return (0, 1200);

        int tbW = tb.Right - tb.Left;
        double sc = _scale > 0 ? _scale : 1.0;
        int w = (int)Math.Round(WidthDip * sc);
        int maxDip = (int)Math.Max(0, Math.Round((tbW - w) / sc));
        return (0, maxDip);
    }

    /// <summary>回到出厂：自动摆位 + 默认宽度。</summary>
    internal void ResetPosition()
    {
        _settings.TaskbarLeftDip = -1;
        _settings.TaskbarPlace = PlaceKey(TaskbarPlace.Auto);
        _settings.TaskbarWidthDip = BaseWidthDip;
        _settings.Save();
        Reposition(true);
        LogSink.Write("[taskbar] 位置与大小都已重置（自动 + 宽 84）");
    }

    /// <summary>
    /// 喂一帧数据过来。只在显示内容真的变了才重画，省点 CPU。
    /// 0.6.0 起多台一起显示，所以这里收的是「算好的那串字 + 颜色」，
    /// 由 TrayApp 决定怎么拼（单台 / 用 / 分隔），任务栏这块只管画。
    /// </summary>
    internal void Apply(string text, Color color)
    {
        if (text == _text && color == _color) return;
        _text = text;
        _color = color;
        Redraw();
    }

    /// <summary>拆掉：先解除父子关系并恢复成普通窗口，再释放。</summary>
    internal void Stop()
    {
        try { if (IsValid) Native.KillTimer(Hwnd, TimerId); } catch { }
        try
        {
            if (IsValid)
            {
                Native.SetParent(Hwnd, IntPtr.Zero);
                int style = Native.GetWindowLongW(Hwnd, Native.GWL_STYLE);
                Native.SetWindowLongW(Hwnd, Native.GWL_STYLE, (style & ~Native.WS_CHILD) | Native.WS_POPUP);
                Native.ShowWindow(Hwnd, Native.SW_HIDE);
            }
        }
        catch (Exception ex)
        {
            LogSink.Write("[taskbar] undock: " + ex.Message);
        }

        _parent = IntPtr.Zero;
        Dispose();
    }

    /// <summary>ULW 窗口的内容由 Redraw 提交，WM_PAINT 不负责绘制。</summary>
    protected override void Paint(Graphics g) { }

    // ---- 鼠标：拖到哪算哪（自动记成自定义档），单击打开面板 ----

    protected override bool WantsHandCursor(int x, int y) => true;

    protected override void OnLeftDown(int x, int y)
    {
        if (!Native.GetCursorPos(out var pt)) return;
        _dragMoved = false;
        _dragging = true;
        _dragCursorX = pt.X;
        _dragOriginX = CurrentX();
    }

    protected override void OnMouseMove(int x, int y, bool entering)
    {
        if (!_dragging) return;
        if (!Native.GetCursorPos(out var pt)) return;
        int dx = pt.X - _dragCursorX;
        if (!_dragMoved && Math.Abs(dx) < DragThreshold) return;
        _dragMoved = true;
        DragTo(_dragOriginX + dx);
    }

    protected override void OnLeftUp(int x, int y)
    {
        if (!_dragging) return;
        _dragging = false;
        if (_dragMoved) SaveManualPosition(CurrentX());
        else _onOpen();
    }

    /// <summary>
    /// 拖动途中捕获被抢走：以前会卡在 _dragging = true，之后 tick 里的自动重排全被挡住、
    /// 松手也存不下位置 —— 表现就是「拖到一半不动了，下次开机又回原位」。
    /// </summary>
    protected override void OnCaptureLost()
    {
        if (!_dragging) return;
        _dragging = false;
        LogSink.Write("[taskbar] 拖动被系统中断，按当前位置收尾 moved=" + _dragMoved);
        if (_dragMoved) SaveManualPosition(CurrentX());
    }

    private int CurrentX()
    {
        if (_parent == IntPtr.Zero || !Native.IsWindow(_parent)) return 0;
        if (!Native.GetWindowRect(_parent, out var tb)) return 0;
        if (!Native.GetWindowRect(Hwnd, out var me)) return 0;
        return me.Left - tb.Left;
    }

    private void DragTo(int x)
    {
        if (_parent == IntPtr.Zero || !Native.IsWindow(_parent)) return;
        if (!Native.GetWindowRect(_parent, out var tb)) return;
        if (!Native.GetWindowRect(Hwnd, out var me)) return;

        int tbW = tb.Right - tb.Left;
        int w = me.Right - me.Left;
        int h = me.Bottom - me.Top;
        int clamped = Math.Max(0, Math.Min(x, tbW - w));
        if (me.Left - tb.Left == clamped) return;

        Native.MoveWindow(Hwnd, clamped, 0, w, h, false);
        RaiseZOrder();
        Redraw();
    }

    private void SaveManualPosition(int x)
    {
        double dip = _scale > 0 ? x / _scale : x;
        _settings.TaskbarLeftDip = Math.Round(dip, 2);
        _settings.TaskbarPlace = PlaceKey(TaskbarPlace.Custom);
        _settings.Save();
        LogSink.Write("[taskbar] 手动位置 x=" + x + " dip=" + _settings.TaskbarLeftDip.ToString("F2"));
    }

    // ---- 绘制 ----

    private const float FitPaddingPx = 2f;
    private const float MinFontPx = 6f;

    /// <summary>
    /// 逻辑字号（pt，随 84dip→11pt 的宽度档位走）× 窗口缩放 → 像素大小。
    /// 必须配合 <see cref="CreateFont"/> 的 GraphicsUnit.Pixel 使用，不能再用 GraphicsUnit.Point：
    /// issue #13 —— 每帧画的 DIB 位图在高 DPI 屏上自带 96×缩放 的分辨率（175% 屏是 168dpi），
    /// Graphics.FromImage 继承这个 DPI，Point 字体于是被再乘一次 DPI/96（11pt 当 19.25pt 画），
    /// 「14.1W」量出来 153.8px > 147px 的 84dip 窗口，GDI+ 居中+NoWrap 放不下就把尾部整字丢掉，
    /// 于是 8.1W 还完整、14.1W 只剩 14.1 —— 看起来就是「≥10W 时 W 不见了」。
    /// 像素单位不随 Graphics 的 DPI 变化（96/168dpi 位图上量出来一样），从根上避开二次放大。
    /// </summary>
    internal static float FontPx(double pt, double scale) => (float)(pt * scale * 96.0 / 72.0);

    internal static Font CreateFont(float px)
        => new("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);

    internal static StringFormat NewTextFormat() => new()
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
    };

    /// <summary>
    /// 用真正绘制时的字体/格式量宽度，超宽就等比缩字号，保证整串（含末尾 W）都落在窗口内。
    /// GDI+ 遇到放不下的串不会自己省略或裁一半，而是把尾部字符整个丢掉；单台 5 个字符在
    /// 84dip 下始终放得下，但多台那串（最长 4 台「12.3/12.3/12.3/…W」，16 字）在 160dip
    /// 上限下量出来 275px，必须靠这里兜底。
    /// </summary>
    internal static float FitFontPx(Graphics g, string text, float wantedPx, int widthPx)
    {
        if (string.IsNullOrEmpty(text) || wantedPx <= 0 || widthPx <= 0) return wantedPx;
        float limit = Math.Max(4f, widthPx - 2 * FitPaddingPx);
        float px = wantedPx;
        using var fmt = NewTextFormat();
        for (int i = 0; i < 4; i++)
        {
            using var font = CreateFont(px);
            float need = g.MeasureString(text, font, 100000, fmt).Width;
            if (need <= limit) break;
            px = Math.Max(MinFontPx, px * limit / need);
        }
        return px;
    }

    /// <summary>
    /// 任务栏那行字唯一的绘制入口：运行时 Redraw、--render-taskbar 探针、--taskbar-selftest
    /// 都走这里，自检画的就是用户看到的那一版。调用方负责先 g.Clear(Transparent)。
    /// </summary>
    internal static void DrawText(Graphics g, string text, Color color, int widthPx, int heightPx, float wantedPx)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float px = FitFontPx(g, text, wantedPx, widthPx);
        using var font = CreateFont(px);
        using var brush = new SolidBrush(color);
        using var fmt = NewTextFormat();
        g.DrawString(text, font, brush, new RectangleF(0, 0, widthPx, heightPx), fmt);
    }

    private void Redraw()
    {
        if (!IsValid) return;
        if (!Native.GetWindowRect(Hwnd, out var me)) return;

        int w = me.Right - me.Left;
        int h = me.Bottom - me.Top;
        if (w <= 0 || h <= 0) return;

        int parentX = 0, parentY = 0;
        var parent = Native.GetParent(Hwnd);
        if (parent != IntPtr.Zero && Native.GetWindowRect(parent, out var pr))
        {
            parentX = pr.Left;
            parentY = pr.Top;
        }

        string text = _text;
        Color color = _color;
        float wantedPx = FontPx(FontPt, _scale);

        // 子窗口的 UpdateLayeredWindow 坐标是「父客户区坐标」，不是屏幕坐标
        TaskbarPaint.PaintLayered(Hwnd, w, h, me.Left - parentX, me.Top - parentY, (g, cw, ch) =>
        {
            g.Clear(Color.Transparent);
            DrawText(g, text, color, cw, ch, wantedPx);
        });
    }

    // ---- 贴任务栏 ----

    private bool DockToTaskbar()
    {
        var tray = Native.FindWindowW("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return false;

        if (Native.GetParent(Hwnd) != tray)
        {
            int style = Native.GetWindowLongW(Hwnd, Native.GWL_STYLE);
            Native.SetWindowLongW(Hwnd, Native.GWL_STYLE, (style & ~Native.WS_POPUP) | Native.WS_CHILD);

            IntPtr before = Native.GetParent(Hwnd);
            bool parented = Native.SetParent(Hwnd, tray);
            int err = Marshal.GetLastWin32Error();
            Native.SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
            _lastDockError = err;
            LogSink.Write("[taskbar] setparent tray=0x" + tray.ToInt64().ToString("X") +
                          " before=0x" + before.ToInt64().ToString("X") +
                          " ok=" + parented + " err=" + err +
                          " after=0x" + Native.GetParent(Hwnd).ToInt64().ToString("X"));
        }

        if (Native.GetParent(Hwnd) != tray)
        {
            _parent = IntPtr.Zero;
            return false;
        }

        _parent = tray;
        Native.ShowWindow(Hwnd, Native.SW_SHOWNA);
        return Reposition(true);
    }

    /// <summary>
    /// 把自己提到兄弟窗口最前面。0.5.4 之前一辈子只调一次不带 z 序的 SetWindowPos，
    /// 于是拖到托盘区就被 TrayNotifyWnd 盖住 —— issue #7 的「看不到 / 挪不过去」。
    /// </summary>
    private void RaiseZOrder()
    {
        if (!IsValid) return;
        Native.SetWindowPos(Hwnd, new IntPtr(Native.HWND_TOP), 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    private bool Reposition(bool force = false)
    {
        if (_parent == IntPtr.Zero || !Native.IsWindow(_parent)) return false;
        if (!Native.GetWindowRect(_parent, out var tb)) return false;

        int tbW = tb.Right - tb.Left;
        int tbH = tb.Bottom - tb.Top;
        if (tbW <= tbH) return false;   // 竖向任务栏：这一版不处理

        uint dpi = Native.GetDpiForWindow(_parent);
        _scale = Math.Max(1.0, (dpi < 48 ? 96u : dpi) / 96.0);
        int w = (int)Math.Round(WidthDip * _scale);
        int gap = (int)Math.Round(GapDip * _scale);

        int startLeft = -1, startRight = -1;
        var start = Native.FindWindowExW(_parent, IntPtr.Zero, "Start", null);
        if (start != IntPtr.Zero && Native.GetWindowRect(start, out var sr) && sr.Left >= tb.Left && sr.Left < tb.Right)
        {
            startLeft = sr.Left - tb.Left;
            startRight = sr.Right - tb.Left;
        }

        int trayLeft = -1;
        var tray = Native.FindWindowExW(_parent, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out var tr) && tr.Left > tb.Left && tr.Left < tb.Right)
            trayLeft = tr.Left - tb.Left;

        int x = PlaceX(Place, tbW, w, gap, startLeft, startRight, trayLeft,
                       _settings.TaskbarLeftDip, _scale);

        bool same = !force
            && Native.GetWindowRect(Hwnd, out var cur)
            && cur.Left == tb.Left + x && cur.Top == tb.Top
            && cur.Right - cur.Left == w && cur.Bottom - cur.Top == tbH;

        if (!same)
        {
            Native.MoveWindow(Hwnd, x, 0, w, tbH, false);
            Width = w;
            Height = tbH;
            Redraw();
        }

        // 每拍都提一次 z 序：任务栏自己也会插新窗口（托盘展开、通知区更新），早点把位置抢回来
        RaiseZOrder();
        return true;
    }

    // ---- 定时自愈 ----

    protected override void OnTimer(int id)
    {
        if (id != 1) return;
        try
        {
            if (_parent == IntPtr.Zero
                || !Native.IsWindow(_parent)
                || Native.GetParent(Hwnd) != _parent)
            {
                _parent = IntPtr.Zero;
                if (DateTime.UtcNow < _nextRetry) return;

                if (DockToTaskbar())
                {
                    if (_failStreak > 0)
                        LogSink.Write("[taskbar] 重新挂上了（之前连续失败 " + _failStreak + " 次）");
                    _failStreak = 0;
                    _nextRetry = DateTime.MinValue;
                }
                else
                {
                    _failStreak++;
                    int delayMs = Math.Min(30_000, 500 * (1 << Math.Min(_failStreak, 6)));
                    _nextRetry = DateTime.UtcNow.AddMilliseconds(delayMs);
                    if (_failStreak == 1)
                        LogSink.Write(_lastDockError == 5
                            ? "[taskbar] 挂不上任务栏：系统拒绝了 SetParent（错误 5 / 拒绝访问）。多半是启动本程序的进程权限比 explorer 低，正常双击启动就好了。"
                            : "[taskbar] 挂不上任务栏（错误 " + _lastDockError + "），" + delayMs + "ms 后再试");
                }

                return;
            }

            if (!_dragging) Reposition();
        }
        catch (Exception ex)
        {
            LogSink.Write("[taskbar] tick: " + ex.Message);
        }
    }
}

/// <summary>UpdateLayeredWindow 画一张 32 位 ARGB 位图贴到窗口上。</summary>
internal static class TaskbarPaint
{
    internal static bool PaintLayered(IntPtr hwnd, int w, int h, int dstX, int dstY, Action<Graphics, int, int> draw)
    {
        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        IntPtr memDc = Native.CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
            return false;
        }

        var bmi = new Native.BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h;          // 负数 = 自上而下
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = 0;      // BI_RGB

        IntPtr hDib = Native.CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hDib == IntPtr.Zero)
        {
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
            return false;
        }

        IntPtr old = Native.SelectObject(memDc, hDib);
        bool ok;
        try
        {
            using (var bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppArgb, bits))
            {
                // 这层 DIB 位图默认带屏幕 DPI（高缩放屏上是 168 等），Graphics 会继承；
                // 钉回 96 作双保险：以后就算有人在回调里用 Point 字体，也不会再被二次放大。
                // 必须在 Graphics.FromImage 之前设置，Graphics 在创建时就记下 DPI。
                bmp.SetResolution(96, 96);
                using var g = Graphics.FromImage(bmp);
                draw(g, w, h);

                var dst = new Native.POINT(dstX, dstY);
                var size = new Native.SIZE { cx = w, cy = h };
                var src = new Native.POINT(0, 0);
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Native.AC_SRC_ALPHA,
                };
                ok = Native.UpdateLayeredWindow(hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
            }
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(hDib);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }

        return ok;
    }
}

/// <summary>
/// issue #13 的回归自测（<c>--taskbar-selftest</c>，也挂在 CI 的 check-ui 里）。
/// 不连充电器、不要任务栏，纯 GDI+：验证任务栏那行字在 100%~250% 缩放、56~160dip 宽度、
/// 单台/多台/掉线各种串下，整串（尤其是结尾的 W）都落在窗口里、没有被 GDI+ 整字丢掉。
///
/// 覆盖点：
///   1. 字体现用 GraphicsUnit.Pixel（Point 在高 DPI 的 DIB 上会被二次放大，是 #13 的根因）；
///   2. 同一像素字号在 96dpi 与 168dpi 位图上量宽、墨迹一致（像素字体不随 Graphics DPI 缩放）；
///   3. 单台各串在 7 档缩放 × 7 档宽度下都不缩字号且放得下；
///   4. 多台各串按运行时同款「宽度随字数撑开」规则取宽，拟合字号后放得下；
///   5. 175% 缩放、84dip（147px）窗口下「14.1W」与「8.1W」都完整画出 W（issue 截图场景）；
///   6. 4 台长串在 160dip 下确实触发了缩字号，且缩完仍放得下、W 仍在。
/// </summary>
internal static class TaskbarTextSelfCheck
{
    private static int _bad;

    private static void Check(string what, bool ok)
    {
        if (ok) return;
        _bad++;
        LogSink.Write("[taskbar-selftest] 失败：" + what);
    }

    private readonly record struct Ink(int MinX, int MaxX, int MinY, int MaxY, int Runs)
    {
        public int Width => MaxX < 0 ? 0 : MaxX - MinX + 1;
    }

    private static Ink MeasureInk(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            byte[] buf = new byte[stride * bmp.Height];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
            var cols = new bool[bmp.Width];
            for (int y = 0; y < bmp.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    if (buf[row + x * 4 + 3] < 8) continue;
                    cols[x] = true;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return new Ink(-1, -1, -1, -1, 0);
            int runs = 0;
            bool inRun = false;
            for (int x = 0; x < bmp.Width; x++)
            {
                if (cols[x] && !inRun) { runs++; inRun = true; }
                else if (!cols[x]) inRun = false;
            }
            return new Ink(minX, maxX, minY, maxY, runs);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>按指定位图 DPI 画一次，返回墨迹包围盒。DPI 决定 Graphics 继承的分辨率。</summary>
    private static Ink RenderInk(string text, float px, int w, int h, float dpi)
    {
        using var bmp = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
        bmp.SetResolution(dpi, dpi);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        TaskbarWindow.DrawText(g, text, WattStyle.Cool, w, h, px);
        return MeasureInk(bmp);
    }

    private static float MeasureText(Graphics g, string text, float px)
    {
        using var font = TaskbarWindow.CreateFont(px);
        using var fmt = TaskbarWindow.NewTextFormat();
        return g.MeasureString(text, font, 100000, fmt).Width;
    }

    private static float WantedPx(int widthDip, double scale)
        => TaskbarWindow.FontPx(TaskbarWindow.BaseFontPt * widthDip / TaskbarWindow.BaseWidthDip, scale);

    private static int WindowW(int widthDip, double scale) => (int)Math.Round(widthDip * scale);

    private static int WindowH(double scale) => Math.Max(16, (int)Math.Round(48 * scale));

    public static int Run()
    {
        _bad = 0;
        const float FitTol = 0.15f;
        double[] scales = { 1.0, 1.25, 1.5, 1.75, 2.0, 2.25, 2.5 };
        int[] widths = { 56, 72, 84, 104, 120, 140, 160 };
        string[] singles = { "8.1W", "9.9W", "10.0W", "14.1W", "32.2W", "65.4W", "100W", "120W", "240W", "--" };
        string[] multis = { "20.1/32.2W", "1.0/2.0/3.0W", "12.3/12.3/12.3/…W", "120/120/120/…W", "--/--/--/--W" };

        // 1) 字体单位必须是像素：Point 会在高 DPI 位图上被 Graphics 再乘一次 DPI/96
        using (var f = TaskbarWindow.CreateFont(25.67f))
        {
            Check("CreateFont 用 Pixel 单位", f.Unit == GraphicsUnit.Pixel);
            Check("CreateFont 字号为 25.67px", Math.Abs(f.Size - 25.67f) < 0.01f);
        }

        // 2) 同一像素字号、同一窗口尺寸下，96dpi 与 168dpi 位图量宽/墨迹应一致
        using (var b96 = new Bitmap(400, 140, PixelFormat.Format32bppArgb))
        using (var b168 = new Bitmap(400, 140, PixelFormat.Format32bppArgb))
        {
            b96.SetResolution(96, 96);
            b168.SetResolution(168, 168);
            using var g96 = Graphics.FromImage(b96);
            using var g168 = Graphics.FromImage(b168);
            Check("96dpi 位图 Graphics.DpiX=96", Math.Abs(g96.DpiX - 96f) < 0.5f);
            Check("168dpi 位图 Graphics.DpiX=168", Math.Abs(g168.DpiX - 168f) < 0.5f);
            float px175 = WantedPx(84, 1.75);
            Check("175% 84dip 字号=25.67px", Math.Abs(px175 - 25.67f) < 0.05f);
            float n96 = MeasureText(g96, "14.1W", px175);
            float n168 = MeasureText(g168, "14.1W", px175);
            Check("96/168dpi 像素字体量宽一致（14.1W）", Math.Abs(n96 - n168) < 0.01f);
            Check("96/168dpi 像素字体量宽一致（8.1W）", Math.Abs(MeasureText(g96, "8.1W", px175) - MeasureText(g168, "8.1W", px175)) < 0.01f);
            // 175% 84dip 窗口 147px：14.1W 必须放得下（limit = 147 - 4 = 143）
            float lim = WindowW(84, 1.75) - 4f;
            Check("175% 147px 窗口 14.1W 量宽<=143px", n168 <= lim + FitTol);
            Check("175% 147px 窗口 8.1W 量宽<=143px", MeasureText(g168, "8.1W", px175) <= lim + FitTol);
        }

        // 3) 单台：7 档缩放 × 7 档宽度。字号不缩（宽 84→11pt 的档位已经够），量宽必须落在窗口内。
        using (var bmp = new Bitmap(400, 140, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            bmp.SetResolution(96, 96);
            foreach (double sc in scales)
            {
                foreach (int wd in widths)
                {
                    int wpx = WindowW(wd, sc);
                    float wanted = WantedPx(wd, sc);
                    foreach (string text in singles)
                    {
                        float fit = TaskbarWindow.FitFontPx(g, text, wanted, wpx);
                        string tag = "单台 '" + text + "' " + wd + "dip@" + sc + "x";
                        if (text.Length > 0 && text[^1] == 'W')
                            Check(tag + " 不缩字号", Math.Abs(fit - wanted) < 0.001f);
                        float need = MeasureText(g, text, fit);
                        Check(tag + " 拟合后放得下 need=" + need.ToString("F1") + " limit=" + (wpx - 4),
                            need <= wpx - 4 + FitTol);
                    }
                }
            }

            // 4) 多台：运行时宽度会被 AutoWidthDip 撑开，按同一规则算有效宽度再拟合
            foreach (double sc in scales)
            {
                foreach (int req in new[] { 56, 84, 160 })
                {
                    foreach (string text in multis)
                    {
                        int eff = TaskbarWindow.ClampWidth(Math.Max(req, TaskbarWindow.AutoWidthDip(text)));
                        int wpx = WindowW(eff, sc);
                        float wanted = WantedPx(eff, sc);
                        float fit = TaskbarWindow.FitFontPx(g, text, wanted, wpx);
                        float need = MeasureText(g, text, fit);
                        string tag = "多台 '" + text + "' 有效宽" + eff + "dip@" + sc + "x";
                        Check(tag + " 拟合后放得下 need=" + need.ToString("F1") + " limit=" + (wpx - 4),
                            need <= wpx - 4 + FitTol);
                        Check(tag + " 字号不小于下限", fit >= 6f - 0.001f);
                    }
                }
            }
        }

        // 5) 真画一遍：墨迹必须出现、落在窗口内，且完整串比去掉末尾 W 的同一 px 版本明显更宽。
        //    96dpi 与 168dpi 下墨迹一致（像素字体不吃位图 DPI）。
        foreach (double sc in scales)
        {
            foreach (int wd in new[] { 56, 84, 160 })
            {
                int wpx = WindowW(wd, sc);
                int hpx = WindowH(sc);
                float wanted = WantedPx(wd, sc);
                foreach (string text in new[] { "8.1W", "9.9W", "14.1W", "32.2W", "100W", "120W", "240W" })
                {
                    using var bmp = new Bitmap(wpx, hpx, PixelFormat.Format32bppArgb);
                    bmp.SetResolution(96, 96);
                    using var g = Graphics.FromImage(bmp);
                    float fit = TaskbarWindow.FitFontPx(g, text, wanted, wpx);
                    string tag = "墨迹 '" + text + "' " + wd + "dip@" + sc + "x";
                    Ink full = RenderInk(text, fit, wpx, hpx, 96);
                    Ink tail = RenderInk(text[..^1], fit, wpx, hpx, 96);
                    Check(tag + " 有墨迹", full.Width > 0);
                    Check(tag + " 未越出窗口 x=" + full.MinX + ".." + full.MaxX + " w=" + wpx,
                        full.MinX >= 0 && full.MaxX < wpx);
                    Check(tag + " 末尾 W 已画出（墨迹多 " + (full.Width - tail.Width) + "px）",
                        full.Width - tail.Width >= 4);
                }
            }
        }

        // 6) issue #13 截图场景 + 高 DPI 一致性：175% / 84dip = 147×84，14.1W 与 8.1W 完整画出 W
        {
            int wpx = WindowW(84, 1.75);
            int hpx = WindowH(1.75);
            float fit;
            using (var mb = new Bitmap(400, 140, PixelFormat.Format32bppArgb))
            using (var mg = Graphics.FromImage(mb))
            {
                mb.SetResolution(96, 96);
                fit = TaskbarWindow.FitFontPx(mg, "14.1W", WantedPx(84, 1.75), wpx);
            }
            foreach (string text in new[] { "8.1W", "14.1W" })
            {
                Ink a = RenderInk(text, fit, wpx, hpx, 96);
                Ink b = RenderInk(text, fit, wpx, hpx, 168);
                Ink noW = RenderInk(text[..^1], fit, wpx, hpx, 96);
                Check("175% '" + text + "' 96dpi 墨迹完整", a.Width > 0 && a.MinX >= 0 && a.MaxX < wpx);
                Check("175% '" + text + "' W 已画出（墨迹多 " + (a.Width - noW.Width) + "px）", a.Width - noW.Width >= 8);
                Check("175% '" + text + "' 96/168dpi 墨迹一致（" + a.MinX + ".." + a.MaxX + " vs " + b.MinX + ".." + b.MaxX + "）",
                    Math.Abs(a.MinX - b.MinX) <= 1 && Math.Abs(a.MaxX - b.MaxX) <= 1 && Math.Abs(a.MinY - b.MinY) <= 1 && Math.Abs(a.MaxY - b.MaxY) <= 1);
            }
        }

        // 7) 4 台长串在 160dip 上限下必须确实缩字号（否则 GDI+ 丢尾字），缩完仍放得下且 W 完整
        using (var bmp = new Bitmap(160, 60, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            const string longText = "12.3/12.3/12.3/…W";
            float wanted = WantedPx(160, 1.0);
            float fit = TaskbarWindow.FitFontPx(g, longText, wanted, 160);
            float need = MeasureText(g, longText, fit);
            Check("4台串 160dip 触发缩字号（wanted=" + wanted.ToString("F1") + " fit=" + fit.ToString("F1") + "）", fit < wanted - 0.5f);
            Check("4台串 160dip 缩完放得下 need=" + need.ToString("F1"), need <= 156 + FitTol);
            Ink full = RenderInk(longText, fit, 160, 48, 96);
            Ink tail = RenderInk(longText[..^1], fit, 160, 48, 96);
            Check("4台串 160dip 墨迹范围 x=" + full.MinX + ".." + full.MaxX, full.MinX >= 0 && full.MaxX < 160);
            Check("4台串 160dip 末尾 W 已画出（墨迹多 " + (full.Width - tail.Width) + "px）", full.Width - tail.Width >= 4);
        }

        LogSink.Write("[taskbar-selftest] " + (_bad == 0
            ? "ok 像素字体/96-168dpi 量宽与墨迹一致/单台 7×7×10 不缩字号且放得下/多台 5 串拟合放得下/175% 14.1W·8.1W 含 W/4台长串缩字号含 W 全过"
            : "failed " + _bad));
        return _bad == 0 ? 0 : 1;
    }
}
