namespace CuktechTray;

/// <summary>
/// 多台的「车队」：同时持有 N 个 <see cref="DeviceClient"/>，负责串行启动、采样相位错开、单台失败隔离，
/// 并且对界面**假装成一台**（实现 <see cref="IDeviceView"/>，所有读写都转发给「当前那台」）。
///
/// 为什么要有它：0.5.x 全程序只有一个 client、一份配置，界面各处直接抓着那一个 client。
/// 0.6.0 要么把每个窗口都改成「先选设备再取值」，要么让它们继续以为只有一台 —— 选了后者，
/// 于是 PanelWindow / CaptureWindow / DeviceSettingsWindow 只把字段类型从 DeviceClient 换成 IDeviceView。
/// </summary>
internal sealed class DeviceHub : IDeviceView
{
    private readonly Settings _settings;
    private readonly SynchronizationContext? _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Entry> _all = new();
    private DeviceClient? _current;

    private sealed class Entry
    {
        public required DeviceProfile Profile;
        public required DeviceClient Client;
    }

    public DeviceHub(Settings settings, SynchronizationContext? ui)
    {
        _settings = settings;
        _ui = ui;

        foreach (var p in settings.Devices.Where(d => d.Enabled).ToList())
        {
            var client = new DeviceClient(p, settings, ui);
            _all.Add(new Entry { Profile = p, Client = client });
            Wire(p, client);
        }

        _current = (_all.FirstOrDefault(e => e.Profile.IsComplete) ?? _all.FirstOrDefault())?.Client;
    }

    /// <summary>把一台设备的事件接到车队上：任意一台都往上抛，只有当前那台的才冒充「本机」。</summary>
    private void Wire(DeviceProfile p, DeviceClient client)
    {
        client.Updated += snap =>
        {
            AnyUpdated?.Invoke(p, snap);
            if (ReferenceEquals(_current, client)) Updated?.Invoke(snap);
        };
        client.SettingsUpdated += s =>
        {
            if (ReferenceEquals(_current, client)) SettingsUpdated?.Invoke(s);
        };
        client.CaptureUpdated += a =>
        {
            if (ReferenceEquals(_current, client)) CaptureUpdated?.Invoke(a);
        };
        client.CaptureFinished += r =>
        {
            if (ReferenceEquals(_current, client)) CaptureFinished?.Invoke(r);
        };
    }

    /// <summary>
    /// 设备表变了（向导刚配对完；0.6.x 以后在设置里启用/停用某台也走这里）：
    /// 把手上这些连接全部丢掉，按当前 settings.Devices 重新建一遍。
    /// 旧的异步停掉、不等它 —— 配对完马上要重连，等反而是拖时间。
    /// </summary>
    public void Rebuild()
    {
        var old = _all.ToArray();
        _all.Clear();
        _current = null;
        foreach (var e in old)
        {
            var c = e.Client;
            _ = Task.Run(async () => { try { await c.StopAsync().ConfigureAwait(false); } catch { } });
        }

        foreach (var p in _settings.Devices.Where(d => d.Enabled).ToList())
        {
            var client = new DeviceClient(p, _settings, _ui);
            _all.Add(new Entry { Profile = p, Client = client });
            Wire(p, client);
        }
        _current = (_all.FirstOrDefault(e => e.Profile.IsComplete) ?? _all.FirstOrDefault())?.Client;
        LogSink.Write("[hub] 重建 n=" + _all.Count);
    }

    // ==================== 车队信息 ====================

    /// <summary>所有被管着的设备（含暂时禁用的那些没参与）。</summary>
    public IReadOnlyList<DeviceProfile> Devices => _all.Select(e => e.Profile).ToList();

    /// <summary>当前在看的那台（界面上的「这台」）。</summary>
    public DeviceProfile? CurrentProfile => _current?.Profile;

    /// <summary>
    /// 每台自己的界面门面（按配置顺序）。0.6.0 起每台一块独立面板，
    /// 各自订阅自己那台的 Updated —— 面板 A 收到的是 A 的读数，跟 B 互不干扰。
    /// </summary>
    public IReadOnlyList<(DeviceProfile Profile, IDeviceView View)> Views
        => _all.Select(e => (e.Profile, (IDeviceView)e.Client)).ToList();

    /// <summary>某一台的门面；没有这台（被停用 / 删掉了）返回 null。</summary>
    public IDeviceView? ViewOf(string id) => _all.FirstOrDefault(x => x.Profile.Id == id)?.Client;

    /// <summary>每台设备当前的读数（任务栏 / tooltip 用）。</summary>
    public Snapshot SnapshotOf(string id)
    {
        var e = _all.FirstOrDefault(x => x.Profile.Id == id);
        return e?.Client.Last ?? new Snapshot();
    }

    public bool IsConnected(string id) => _all.FirstOrDefault(x => x.Profile.Id == id)?.Client.Last.Connected == true;

    /// <summary>任意一台都行的时候用：有几台在线。</summary>
    public int ConnectedCount => _all.Count(e => e.Client.Last.Connected);

    /// <summary>全部在线设备的合计功率。</summary>
    public double TotalWatts => _all.Sum(e => e.Client.Last.TotalWatts);

    /// <summary>切到某台。返回 false 表示没有这台或本来就是它。</summary>
    public bool Select(string id)
    {
        var e = _all.FirstOrDefault(x => x.Profile.Id == id);
        if (e is null || ReferenceEquals(e.Client, _current)) return false;
        _current = e.Client;
        CurrentChanged?.Invoke(e.Profile);
        Updated?.Invoke(e.Client.Last);   // 界面立刻换成这一台的最新读数
        return true;
    }

    /// <summary>任意一台更新了（TrayApp 用来算合计、刷 tooltip）。</summary>
    public event Action<DeviceProfile, Snapshot>? AnyUpdated;

    /// <summary>当前那台换了。</summary>
    public event Action<DeviceProfile>? CurrentChanged;

    // ==================== 生命周期 ====================

    /// <summary>
    /// 串行启动：第 i 台等第 i-1 台认证完成（或 6 秒超时）再开始。
    /// 同时打 N 个握手会互相排队，反而更慢、更容易失败。
    /// </summary>
    public void Start() => _ = BootAsync();

    private async Task BootAsync()
    {
        var ct = _cts.Token;
        var n = Math.Max(1, _all.Count);
        for (int i = 0; i < _all.Count; i++)
        {
            if (ct.IsCancellationRequested) return;
            var e = _all[i];
            e.Client.Start();

            if (i < _all.Count - 1)
            {
                // 等这台连上（认证完成）再放下一台；6 秒还没好也别干等
                for (int w = 0; w < 60 && !e.Client.IsReady && !ct.IsCancellationRequested; w++)
                {
                    try { await Task.Delay(100, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                // 相位错开：第 i 台的整体采样往后推 i * PollMs / N，别让两台的命令在适配器里撞在一起
                var stagger = Math.Clamp(_settings.PollMs * (i + 1) / n, 0, 2000);
                if (stagger > 0)
                {
                    try { await Task.Delay(stagger, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
    }

    public void Restart()
    {
        foreach (var e in _all) e.Client.Restart();
    }

    public async Task StopAsync()
    {
        try { _cts.Cancel(); } catch { }
        foreach (var e in _all)
        {
            try { await e.Client.StopAsync().ConfigureAwait(false); }
            catch { /* 单台停不下来不影响别台 */ }
        }
    }

    // ==================== IDeviceView：全部转发给「当前那台」 ====================

    public event Action<Snapshot>? Updated;
    public event Action<DeviceSettingsState>? SettingsUpdated;
    public event Action<CaptureAccumulator>? CaptureUpdated;
    public event Action<CaptureResult>? CaptureFinished;

    public Snapshot Last => _current?.Last ?? new Snapshot();
    public int PortSwitch => _current?.PortSwitch ?? 0x0F;
    public int SceneMode => _current?.SceneMode ?? -1;
    public bool IsReady => _current?.IsReady ?? false;
    public DeviceSettingsState DeviceSettings => _current?.DeviceSettings ?? new DeviceSettingsState();
    public bool Capturing => _current?.Capturing ?? false;
    public int CapturePort => _current?.CapturePort ?? -1;
    public CaptureAccumulator? CaptureStats => _current?.CaptureStats;
    public CaptureResult? LastCapture => _current?.LastCapture;

    public Task<DeviceClient.ControlResult> SetPortEnabledAsync(int portIndex, bool enabled, CancellationToken ct = default)
        => _current?.SetPortEnabledAsync(portIndex, enabled, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetPortSwitchAsync(int mask, CancellationToken ct = default)
        => _current?.SetPortSwitchAsync(mask, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetSceneModeAsync(int mode, CancellationToken ct = default)
        => _current?.SetSceneModeAsync(mode, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> RefreshSceneModeAsync(CancellationToken ct = default)
        => _current?.RefreshSceneModeAsync(ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> RefreshAsync(CancellationToken ct = default)
        => _current?.RefreshAsync(ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceSettingsState> ReadDeviceSettingsAsync(CancellationToken ct = default)
        => _current?.ReadDeviceSettingsAsync(ct) ?? Task.FromResult(new DeviceSettingsState());

    public Task<DeviceClient.ControlResult> SetScreenTimeoutAsync(int value, CancellationToken ct = default)
        => _current?.SetScreenTimeoutAsync(value, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetIdleScreenOffAsync(bool on, CancellationToken ct = default)
        => _current?.SetIdleScreenOffAsync(on, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetScreenLockAsync(bool on, CancellationToken ct = default)
        => _current?.SetScreenLockAsync(on, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetUsbLowCurrentAsync(bool on, CancellationToken ct = default)
        => _current?.SetUsbLowCurrentAsync(on, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetLanguageAsync(int value, CancellationToken ct = default)
        => _current?.SetLanguageAsync(value, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetProtocolAsync(int portIndex, ProtocolCap cap, bool on, CancellationToken ct = default)
        => _current?.SetProtocolAsync(portIndex, cap, on, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public Task<DeviceClient.ControlResult> SetCountdownAsync(int portIndex, int minutes, CancellationToken ct = default)
        => _current?.SetCountdownAsync(portIndex, minutes, ct) ?? Task.FromResult(DeviceClient.ControlResult.Fail("还没有连上任何一台"));

    public DeviceClient.ControlResult StartCapture(int portIndex)
        => _current?.StartCapture(portIndex) ?? DeviceClient.ControlResult.Fail("还没有连上任何一台");

    public void StopCapture() => _current?.StopCapture();
}


/// <summary>
/// 多设备数据层的自测（纯内存，不连蓝牙、不写配置）：--multi-selftest 调用。
/// 覆盖老配置迁移、Primary/Active 的选择规则、AddOrUpdate 的同一台判定。
/// </summary>
internal static class MultiDeviceSelfTest
{
    public static int Run()
    {
        int bad = 0;
        void Check(string what, bool ok)
        {
            if (ok) return;
            bad++;
            LogSink.Write("[multi-selftest] 失败：" + what);
        }

        const string tok = "00112233445566778899aabb";

        // 1) 老配置（v2，只有顶层 Mac/TokenHex）搬进 Devices，面板状态一起搬
        var old = new Settings
        {
            ConfigVersion = 2,
            Mac = " 3C:CD:73:27:61:A0 ",
            TokenHex = tok,
            PanelPinned = true,
            PanelX = 120,
            PanelY = 240,
            PanelAlwaysOnTop = true,
            PanelDock = "left",
            PanelCollapsed = true,
            ChartSeconds = 300,
        };
        Check("老配置迁移前就算配好", old.IsComplete);
        old.Migrate();
        Check("迁移后正好一台", old.Devices.Count == 1);
        if (old.Devices.Count == 1)
        {
            var d0 = old.Devices[0];
            Check("MAC 去掉首尾空格", d0.Mac == "3C:CD:73:27:61:A0");
            Check("面板状态搬给第一台",
                d0.PanelPinned && d0.PanelX == 120 && d0.PanelY == 240 && d0.PanelAlwaysOnTop && d0.ChartSeconds == 300
                && d0.PanelDock == "left" && d0.PanelCollapsed);
            Check("镜像回顶层", old.Mac == d0.Mac && old.TokenHex == d0.TokenHex);
        }
        old.Migrate();
        Check("迁移幂等（再跑一次还是一台）", old.Devices.Count == 1);

        // 2) 唯一键：MAC 统一小写
        Check("Id 转小写", new DeviceProfile { Mac = "3C:CD:73:27:61:A0" }.Id == "3c:cd:73:27:61:a0");

        // 3) 名字：没起名就用 MAC 末四位
        var anonymous = new DeviceProfile { Mac = "3C:CD:73:27:61:A0" };
        Check("自动名带末四位", anonymous.DisplayName.EndsWith("61A0", StringComparison.Ordinal));
        var named = new DeviceProfile { Mac = "3C:CD:73:27:61:A0", Name = "书房" };
        Check("起了名就用起的", named.DisplayName == "书房");

        // 4) 两台：Primary 跳过禁用那台，Active 只算启用的
        var two = new Settings { ConfigVersion = 3 };
        two.Devices.Add(new DeviceProfile { Mac = "3C:CD:73:27:61:A0", TokenHex = tok, Enabled = false, Name = "书房" });
        two.Devices.Add(new DeviceProfile { Mac = "3C:CD:73:27:61:A1", TokenHex = tok, Enabled = true, Name = "客厅" });
        Check("Primary 挑启用的那台", two.Primary?.Name == "客厅");
        Check("Active 只有一台", two.Active.Count == 1);
        Check("两台都配好时有配置", two.IsComplete);

        // 5) 配对结果落盘：同一个 MAC 不新增（大小写不同也算同一台），新 MAC 追加
        var updated = two.AddOrUpdate("3c:cd:73:27:61:a1", "aabbccddeeff001122334455", "客厅 2");
        Check("同 MAC 不新增", two.Devices.Count == 2);
        Check("同 MAC 更新到那台", updated.Name == "客厅 2" && updated.TokenHex == "aabbccddeeff001122334455");
        Check("重新配对会把它打开", updated.Enabled);
        two.AddOrUpdate("3C:CD:73:27:61:A2", tok, "");
        Check("新 MAC 追加第三台", two.Devices.Count == 3);

        // 6) token 不像 token 的不算配好
        var broken = new Settings { ConfigVersion = 3 };
        broken.Devices.Add(new DeviceProfile { Mac = "3C:CD:73:27:61:A0", TokenHex = "xyz" });
        Check("token 不对不算配好", !broken.IsComplete);

        // 7) 任务栏那串的拼法（/ 分隔、掉线写 --、四台起留省略号）
        Check("单台 32.2W", WidgetLabel.Compose(new[] { (true, 32.2) }, out _) == "32.2W");
        Check("单台没连写 --", WidgetLabel.Compose(new[] { (false, 0.0) }, out _) == "--");
        Check("两台 20.1/32.2W", WidgetLabel.Compose(new[] { (true, 20.1), (true, 32.2) }, out _) == "20.1/32.2W");
        Check("掉线那台写 --", WidgetLabel.Compose(new[] { (true, 20.1), (false, 0.0) }, out _) == "20.1/--W");
        Check("都没连是 --/--W", WidgetLabel.Compose(new[] { (false, 0.0), (false, 0.0) }, out bool noneOn) == "--/--W" && !noneOn);
        Check("三台全写", WidgetLabel.Compose(new[] { (true, 1.0), (true, 2.0), (true, 3.0) }, out _) == "1.0/2.0/3.0W");
        Check("四台留省略号",
            WidgetLabel.Compose(new[] { (true, 1.0), (true, 2.0), (true, 3.0), (true, 4.0) }, out _) == "1.0/2.0/3.0/…W");

        // 贴边浮球只存在于 AOT 版（EdgeDock.cs 不在 Linux 工程的编译列表里），
        // 所以这里用 WINDOWS 条件编译：net8.0-windows 会定义它，Linux 的 net8.0 不会。
#if WINDOWS
        Check("贴边几何", EdgeDock.SelfCheck(out var dockReport));
        if (dockReport.Length > 0 && dockReport != "ok")
            LogSink.Write("[multi-selftest] 贴边\n" + dockReport);
        LogSink.Write("[multi-selftest] " + (bad == 0 ? "ok 迁移/唯一键/名字/Primary/AddOrUpdate/任务栏串/贴边 全过" : "failed " + bad));
#else
        LogSink.Write("[multi-selftest] " + (bad == 0 ? "ok 迁移/唯一键/名字/Primary/AddOrUpdate/任务栏串 全过" : "failed " + bad));
#endif
        return bad == 0 ? 0 : 1;
    }
}
