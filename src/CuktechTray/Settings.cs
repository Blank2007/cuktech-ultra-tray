using System.Text.Json;
using System.Text.Json.Serialization;

namespace CuktechTray;

/// <summary>
/// AOT 下的序列化入口：ILC 会把反射版 JsonSerializer 的反射元数据裁掉，
/// 所以这里用源生成器把 Settings 的读写编译成直接代码（WinForms 老版本也走这条，行为一致）。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 一台充电器的配置（0.6.0 起支持多台同时连）。
/// 注意面板的「固定 / 位置 / 置顶 / 曲线时长」也搬到这里了 —— 每台一块面板，各自记各自的；
/// 原来这几个字段写在 Settings 上，是「全程序只有一块面板」的遗留。
/// </summary>
internal sealed class DeviceProfile
{
    public string Mac { get; set; } = "";

    /// <summary>给这台起的名字（「书房」「客厅」）；空着就用 MAC 末四位自动拼一个。</summary>
    public string Name { get; set; } = "";

    public string TokenHex { get; set; } = "";

    /// <summary>用户把它关掉（不再连它）时置 false；配置留着，随时能再打开。</summary>
    public bool Enabled { get; set; } = true;

    // ---- 以下是 0.6.0 从 Settings 下沉过来的「面板状态」，每台一份 ----

    public bool PanelPinned { get; set; }
    public int PanelX { get; set; } = int.MinValue;
    public int PanelY { get; set; } = int.MinValue;
    public bool PanelAlwaysOnTop { get; set; }

    /// <summary>
    /// 面板贴在哪条屏幕边上：""（不贴）/ left / right / top / bottom。
    /// 跟 <see cref="PanelPinned"/> 无关：贴边只决定位置，固定才决定失焦收不收。
    /// </summary>
    public string PanelDock { get; set; } = "";

    /// <summary>
    /// 贴边之后的静息态是不是浮球。false = 展开的整块面板贴在边上。
    /// 没贴边时这个值不生效。老配置没有这个字段，反序列化得到 false。
    /// </summary>
    public bool PanelCollapsed { get; set; }

    public int ChartSeconds { get; set; } = 60;

    /// <summary>拿 MAC 当唯一键（统一小写冒号形式，避免大小写不一致时认成两台）。</summary>
    [JsonIgnore]
    public string Id => Mac.Trim().ToLowerInvariant();

    [JsonIgnore]
    public bool IsComplete =>
        Mac.Trim().Length > 0 &&
        TokenHex.Length == 24 && TokenHex.All(Uri.IsHexDigit);

    [JsonIgnore]
    public byte[] TokenBytes => Convert.FromHexString(TokenHex);

    /// <summary>没起名字时的默认名：「10 号 Ultra · 61A0」（MAC 末四位，两台一眼能分开）。</summary>
    [JsonIgnore]
    public string AutoName
    {
        get
        {
            var hex = Mac.Replace(":", "").Trim();
            return hex.Length >= 4 ? "10 号 Ultra · " + hex[^4..].ToUpperInvariant() : "10 号 Ultra";
        }
    }

    /// <summary>界面和 tooltip 上显示的名字。</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? AutoName : Name.Trim();

    /// <summary>
    /// 这台设备上由**本机**计时的定时关闭（0.6.1）。
    /// 注意：单口那种「N 分钟后断电」是写给充电器自己执行的（PIID 9~12），不进这里 ——
    /// 充电器自己记着，关掉电脑也照断，没必要在本地重复记一份。
    /// 存在这里的只有「到点了得由这台电脑去关」的那些：关全部口、按钟点关、每天关。
    /// </summary>
    public List<TimerRule> Timers { get; set; } = new();
}

/// <summary>
/// 一条「到点关掉输出」的定时（0.6.1）。由 <c>TimerService</c> 每秒比一次时间。
///
/// 为什么不用设备端的倒计时：设备只认「多少分钟后关这一口」（PIID 9~12，最长 1440 分钟），
/// 「今天 23:30 关全部口」和「每天 22:00 关」这两种它表达不了，只能本机守着。
/// 代价是电脑关着不生效 —— 这一点在界面文案里如实写了。
/// </summary>
internal sealed class TimerRule
{
    /// <summary>"after" = 从现在算 N 分钟后；"clock" = 到某个钟点（可以每天重复）。</summary>
    public string Kind { get; set; } = "after";

    /// <summary>Kind=after 时的分钟数（15/30/60/120/240，也接受任意 1..1440）。</summary>
    public int Minutes { get; set; } = 30;

    /// <summary>Kind=clock 时的钟点，"22:30"（本地时间，24 小时制）。</summary>
    public string AtLocal { get; set; } = "22:00";

    /// <summary>Kind=clock 且为 true：每天这个点都关一次；false：只关一次。</summary>
    public bool Daily { get; set; }

    /// <summary>-1 = 关全部口；0..3 = 只关 C1 / C2 / C3 / A。</summary>
    public int Port { get; set; } = -1;

    /// <summary>建这条规则的时刻（Unix 秒）。Kind=after 用它 + Minutes 算触发时刻。</summary>
    public long CreatedUnix { get; set; }

    /// <summary>
    /// 最近一次真正执行的时刻（Unix 秒，0 = 从没执行过）。只有「每天重复」的规则需要它：
    /// 到点后有 2 小时的补执行宽限窗，同一天里不能因为还在窗内就重复关。
    /// </summary>
    public long LastFireUnix { get; set; }

    /// <summary>界面上的说法，例如「30 分钟后」「今天 22:30」「每天 07:00」。</summary>
    [JsonIgnore]
    public string WhenLabel
    {
        get
        {
            if (Kind == "after") return Minutes + " 分钟后";
            return (Daily ? "每天 " : "") + (AtLocal.Length > 0 ? AtLocal : "?");
        }
    }

    /// <summary>界面上的说法，例如「关全部口」「只关 C1」。</summary>
    [JsonIgnore]
    public string WhatLabel => Port < 0 || Port > 3 ? "关全部口" : "只关 " + Snapshot.PortNames[Port];

    /// <summary>下一次该响的时刻（本地时间）。null = 这条已经作废，调用方直接删掉。</summary>
    public DateTime? Due(DateTime now)
    {
        if (Kind == "after")
        {
            var fire = DateTimeOffset.FromUnixTimeSeconds(CreatedUnix).LocalDateTime.AddMinutes(Minutes);
            // 超过 2 小时还没轮到（电脑睡了 / 程序没开）就当过期，别在半夜突然断电
            return fire >= now.AddHours(-2) ? fire : (DateTime?)null;
        }

        if (!TryParseClock(AtLocal, out int hh, out int mm)) return null;
        var today = now.Date.AddHours(hh).AddMinutes(mm);

        if (Daily)
        {
            if (today >= now) return today;
            // 到点后 2 小时内还算今天这一班（睡一觉醒来补执行），过了就等明天
            return now - today <= TimeSpan.FromHours(2) ? today : today.AddDays(1);
        }

        // 一次性的钟点：锚在「建这条规则的那一刻」，只认它第一次落到的那个钟点。
        // 用建立时刻起算而不是用 now 起算，是为了让「电脑睡过了这一个」能真的作废 ——
        // 否则每次都会算出「今天的 22:30」，睡到第二天凌晨还会被当成「今晚 22:30」再等一圈，
        // 半夜突然断电。没记建立时刻（老配置）就只能退回按 now 算的宽松语义。
        DateTime at;
        if (CreatedUnix > 0)
        {
            var created = DateTimeOffset.FromUnixTimeSeconds(CreatedUnix).LocalDateTime;
            at = created.Date.AddHours(hh).AddMinutes(mm);
            if (at <= created) at = at.AddDays(1);
        }
        else
        {
            at = today >= now || now - today <= TimeSpan.FromHours(2) ? today : today.AddDays(1);
        }

        return at >= now.AddHours(-2) ? at : (DateTime?)null;
    }

    /// <summary>到期后是否保留（每天重复的留着，其余执行完删掉）。</summary>
    [JsonIgnore]
    public bool Repeats => Kind == "clock" && Daily;

    private static bool TryParseClock(string? text, out int hh, out int mm)
    {
        hh = 0; mm = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2) return false;
        return int.TryParse(parts[0], out hh) && int.TryParse(parts[1], out mm)
               && hh is >= 0 and <= 23 && mm is >= 0 and <= 59;
    }
}

/// <summary>托盘程序的本地配置：设备 MAC + 12 字节登录 token（从工具链导出的 result.json 自动导入）。</summary>
internal sealed class Settings
{
    private const int CurrentConfigVersion = 3;

    /// <summary>配置结构版本，用来把老配置迁移到新语义（0 = 旧版，没写过这个字段）。</summary>
    public int ConfigVersion { get; set; }

    public string Mac { get; set; } = "";
    public string TokenHex { get; set; } = "";

    /// <summary>
    /// 多台设备的配置（0.6.0 起）。上面那两个 Mac/TokenHex 变成「第一台的镜像」：
    /// 存盘时从 Devices[0] 同步过去，这样用户退回 0.5.x 的老版本仍然能连第一台。
    /// </summary>
    public List<DeviceProfile> Devices { get; set; } = new();
    public int PollMs { get; set; } = 1000;
    public bool AutoStart { get; set; }
    public bool ShowTenthsOfWatt { get; set; } = true;

    /// <summary>托盘图标风格：Badge / Dark / Flat / Minimal / Bolt。</summary>
    public string IconStyle { get; set; } = "Dark";

    /// <summary>是否已经提示过「我常驻在托盘里」，只提示一次。</summary>
    public bool ShowedTrayTip { get; set; }

    /// <summary>面板是否固定常驻在桌面上。</summary>
    public bool PanelPinned { get; set; }

    /// <summary>面板固定时的位置（int.MinValue 表示没记过）。</summary>
    public int PanelX { get; set; } = int.MinValue;
    public int PanelY { get; set; } = int.MinValue;

    /// <summary>
    /// 面板是否「始终在最前」（压在其他窗口上面）。与 PanelPinned 是两件事：
    /// 那个是「固定到桌面、不自己收起」，这个是 Z 序，两个开关可以同时开。
    /// </summary>
    public bool PanelAlwaysOnTop { get; set; }

    /// <summary>占位面板（还没配对）的贴边。有设备之后记在 <see cref="DeviceProfile.PanelDock"/>。</summary>
    public string PanelDock { get; set; } = "";

    /// <summary>占位面板是否收成浮球。语义同 <see cref="DeviceProfile.PanelCollapsed"/>。</summary>
    public bool PanelCollapsed { get; set; }

    /// <summary>任务栏里是否显示一块实时功率小窗。</summary>
    public bool TaskbarWidget { get; set; } = true;

    /// <summary>
    /// 任务栏小窗左边距（dip，从任务栏左沿算起）。负数表示自动，摆在开始按钮左边；
    /// 用户在数字上按住拖动后写这里，下次启动照旧放在那。
    /// </summary>
    public double TaskbarLeftDip { get; set; } = -1;

    /// <summary>
    /// 任务栏数字的摆位方式：auto（开始按钮左边）/ center（屏幕正中）/ right（靠托盘左边）/ custom（用 TaskbarLeftDip）。
    /// 0.5.4 起不再只有「拖到哪算哪」一条路 —— issue #7 的用户说拖不到右边，那就让它能直接选。
    /// </summary>
    public string TaskbarPlace { get; set; } = "auto";

    /// <summary>
    /// 任务栏数字块的宽度（dip）。字号跟着宽度走：11 × 宽 / 84，所以拉宽不会把字切掉。
    /// 允许范围 56..160，超出按边界算。
    /// </summary>
    public double TaskbarWidthDip { get; set; } = 84;

    /// <summary>
    /// Linux 桌面功率条的位置（像素，相对屏幕左上角）。int.MinValue = 还没拖过，
    /// 默认贴在工作区右上角。Windows 不读这两个字段；老的 settings.json 没有它们时
    /// 反序列化成默认值，写回去多两个键，旧版本会忽略不认识的字段。
    /// </summary>
    public int LinuxPillX { get; set; } = int.MinValue;
    public int LinuxPillY { get; set; } = int.MinValue;

    /// <summary>
    /// 面板「曲线」页签显示多长的时间窗（秒）。10..1800，默认 60。
    /// 点页签右上角那枚胶囊会在 1/5/15/30 分钟之间循环，右键菜单里还能自己填。
    /// </summary>
    public int ChartSeconds { get; set; } = 60;

    /// <summary>
    /// 打开软件时要不要自己查一次更新。默认开：用户要的是「每次打开自己查一遍」，
    /// 但又不想被强制 —— 菜单里可以关掉，关掉之后只有手点「检查更新…」才查。
    /// </summary>
    public bool CheckUpdatesOnStart { get; set; } = true;

    /// <summary>
    /// 用户是否已经在第一次打开时点过「同意并继续」。
    /// 0.4.6 之前没有这扇门（隐私说明只是向导里一行字），0.4.7 起第一次启动必须先过这一屏。
    /// 老版本升级上来的用户这里是 false，会再看一次，看完就写进 settings.json。
    /// </summary>
    public bool PrivacyAccepted { get; set; }

    private static string? _resolvedPath;

    /// <summary>
    /// 自测把配置指到临时文件，避免 --selftest 把用户的 settings.json 盖掉。
    /// 正常运行留 null。
    /// </summary>
    internal static string? FilePathOverride { get; set; }

    /// <summary>
    /// 配置文件的落点。优先跟 exe 同目录（便携模式，拷走就带走配置）；
    /// 如果 exe 放在 Program Files 这类不可写的地方，就退到 %LOCALAPPDATA%\CuktechTray\settings.json。
    /// Linux 上 LocalApplicationData 是 ~/.local/share。
    /// </summary>
    public static string FilePath
    {
        get
        {
            if (FilePathOverride is not null) return FilePathOverride;
            if (_resolvedPath is not null) return _resolvedPath;

            var portable = Path.Combine(AppContext.BaseDirectory, "settings.json");
            if (File.Exists(portable) || CanWriteTo(AppContext.BaseDirectory))
                return _resolvedPath = portable;

            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CuktechTray");
                Directory.CreateDirectory(dir);
                return _resolvedPath = Path.Combine(dir, "settings.json");
            }
            catch
            {
                return _resolvedPath = portable; // 两边都写不了：还是指向 exe 目录，Save 会静默失败
            }
        }
    }

    private static bool CanWriteTo(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".write-probe");
            using (var fs = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
            }
            return true;
        }
        catch { return false; }
    }

    public static Settings Load()
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var s = JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.Settings);
                if (s is not null)
                {
                    // 没配好（缺 MAC / token）时不要再把整份配置丢掉重来：
                    // 丢掉等于「同意过的隐私说明、拖好的任务栏位置、曲线时长」全忘掉，
                    // 下次启动又弹一遍同意门。这里只补登录信息，别的一律留着。
                    if (!s.IsComplete) s.ImportFromTokenResult();

                    // v1：常驻面板不再等于「总在最前」。旧配置里那个 true 是程序自己写的，不是用户选的。
                    // v2：修「锁屏后回来面板偶尔还压在最上面」——把历史遗留的置顶标志再清一次，
                    //     真想要置顶在面板右键菜单里重新勾一次即可（默认就是关的）。
                    // v3：支持多台 —— 把「只有一台」的老配置搬进 Devices，面板的位置/固定/置顶/曲线时长
                    //     一起搬给第一台，用户原来固定好的那块位置不会丢。
                    s.Migrate();
                    if (s.ConfigVersion < CurrentConfigVersion || !s.IsComplete)
                    {
                        s.ConfigVersion = CurrentConfigVersion;
                        s.Save();
                    }
                    return s;
                }
            }
            catch { /* 配置损坏就重新导入 */ }
        }

        var fresh = new Settings { ConfigVersion = CurrentConfigVersion };
        fresh.ImportFromTokenResult();
        fresh.Migrate();
        if (fresh.IsComplete) fresh.Save();
        return fresh;
    }

    /// <summary>至少有一台能连（老版本只认顶层那对 Mac/TokenHex，这里两个都算上）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsComplete => Devices.Any(d => d.IsComplete) || LegacyComplete;

    [System.Text.Json.Serialization.JsonIgnore]
    private bool LegacyComplete =>
        !string.IsNullOrWhiteSpace(Mac) &&
        TokenHex.Length == 24 && TokenHex.All(Uri.IsHexDigit);

    /// <summary>默认要连的那台：优先「启用且配好」的第一台。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DeviceProfile? Primary =>
        Devices.FirstOrDefault(d => d.Enabled && d.IsComplete)
        ?? Devices.FirstOrDefault(d => d.IsComplete)
        ?? Devices.FirstOrDefault();

    /// <summary>启用的设备，按配置顺序 —— 启动时按这个顺序串行连。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<DeviceProfile> Active => Devices.Where(d => d.Enabled && d.IsComplete).ToList();

    [System.Text.Json.Serialization.JsonIgnore]
    public byte[] TokenBytes => Convert.FromHexString(TokenHex);

    /// <summary>
    /// v2 → v3 迁移：把「只有一台」的老配置搬进 Devices。
    /// 幂等 —— Devices 里已经有东西就什么都不做，每次 Load 都跑一遍也无害。
    /// </summary>
    internal void Migrate()
    {
        if (Devices.Count == 0 && !string.IsNullOrWhiteSpace(Mac))
        {
            Devices.Add(new DeviceProfile
            {
                Mac = Mac.Trim(),
                TokenHex = TokenHex.Trim().ToLowerInvariant(),
                Enabled = true,
                // 面板状态一起搬给第一台：老用户固定好的那块位置不该因为升级而丢
                PanelPinned = PanelPinned,
                PanelX = PanelX,
                PanelY = PanelY,
                PanelAlwaysOnTop = PanelAlwaysOnTop,
                PanelDock = PanelDock ?? "",
                PanelCollapsed = PanelCollapsed,
                ChartSeconds = ChartSeconds,
            });
        }
        SyncPrimary();
    }

    /// <summary>把 Devices[0] 的登录信息镜像回顶层 Mac/TokenHex（0.5.x 靠这两个字段吃饭）。</summary>
    public void SyncPrimary()
    {
        if (Devices.Count == 0) return;
        Mac = Devices[0].Mac;
        TokenHex = Devices[0].TokenHex;
    }

    /// <summary>配对结果落盘：同一个 MAC 就更新 token，新 MAC 就追加一台（向导用）。</summary>
    public DeviceProfile AddOrUpdate(string mac, string tokenHex, string name = "")
    {
        var id = mac.Trim().ToLowerInvariant();
        var p = Devices.FirstOrDefault(d => d.Id == id);
        if (p is null)
        {
            p = new DeviceProfile { Mac = mac.Trim(), TokenHex = tokenHex.Trim().ToLowerInvariant(), Name = name.Trim() };
            Devices.Add(p);
        }
        else
        {
            if (tokenHex.Trim().Length > 0) p.TokenHex = tokenHex.Trim().ToLowerInvariant();
            if (name.Trim().Length > 0) p.Name = name.Trim();
            p.Enabled = true;
        }
        SyncPrimary();
        return p;
    }

    /// <summary>
    /// 配置写完之后回调一次（参数是真实落盘路径）。
    /// AOT 版把它接到 SecretFile.Harden 上：settings.json 里有每台充电器的 12 字节 token，
    /// 写完之后把文件的 ACL 收紧成「只有当前用户」（issue #11 中危）。
    /// 放在这里而不是直接调用，是因为这份 Settings.cs 是两个版（归档的 WinForms 与 AOT）共用的，
    /// 只有 AOT 版有 SecretFile。默认 null，谁需要谁接。
    /// </summary>
    public static Action<string>? Written;

    public void Save()
    {
        try
        {
            SyncPrimary();
            string json = JsonSerializer.Serialize(this, SettingsJsonContext.Default.Settings);
            string path = FilePath;
            // 先写临时文件再整体替换：直接覆盖写的话，写到一半断电/被结束进程会留下半截 JSON，
            // 下次启动读不出来等于配置全丢（设备、token、面板位置全要重配）。
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            try { Written?.Invoke(path); } catch { /* 收紧权限失败不影响功能 */ }
        }
        catch { /* 只读目录下静默失败，不影响运行 */ }
    }

    /// <summary>从 tools/token-fetch/out/result.json 里挑出 AD1204 这台设备的 MAC 和 token。</summary>
    public bool ImportFromTokenResult()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "token-fetch", "out", "result.json");
            if (!File.Exists(candidate)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(candidate));
                if (!doc.RootElement.TryGetProperty("targets", out var targets)) continue;
                foreach (var t in targets.EnumerateArray())
                {
                    var model = t.TryGetProperty("model", out var mv) ? mv.GetString() : null;
                    var mac = t.TryGetProperty("mac", out var v2) ? v2.GetString() : null;
                    var tok = t.TryGetProperty("token_hex", out var v3) ? v3.GetString() : null;
                    if (tok is null || tok.Length != 24 || mac is null) continue;
                    // 优先挑 model 里带 ad1204 的（10 号 Ultra），否则取第一台能用 BLE 的
                    var isTarget = model?.Contains("ad1204", StringComparison.OrdinalIgnoreCase) == true;
                    if (!isTarget && Mac.Length > 0) continue;
                    Mac = mac;
                    TokenHex = tok.ToLowerInvariant();
                    if (isTarget) return true;
                }
                if (IsComplete) return true;
            }
            catch { }
        }
        return IsComplete;
    }
}