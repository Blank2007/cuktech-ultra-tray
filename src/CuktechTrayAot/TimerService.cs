using System.Collections.Generic;

namespace CuktechTray;

/// <summary>
/// 定时关闭的执行端：谁去关、关成什么样，由上层决定（真机是 <see cref="HubTimerSink"/>，
/// 自测里换成假的）。把它抽出来只有一个目的 —— <see cref="TimerService"/> 的调度逻辑
/// 能在不连充电器的情况下用 <c>--timer-selftest</c> 跑一遍。
/// </summary>
internal interface ITimerSink
{
    /// <summary>这台现在能不能执行（连上了、认证完了）。</summary>
    bool CanRun(string deviceId);

    /// <summary>真去关。</summary>
    Task<(bool Ok, string Error)> ApplyAsync(DeviceProfile profile, TimerRule rule);
}

/// <summary>真机执行端：找到这台设备的连接，按规则写端口开关掩码（PIID 16）。</summary>
internal sealed class HubTimerSink : ITimerSink
{
    private readonly DeviceHub _hub;

    public HubTimerSink(DeviceHub hub) => _hub = hub;

    public bool CanRun(string deviceId) => _hub.ViewOf(deviceId) is { IsReady: true };

    public async Task<(bool Ok, string Error)> ApplyAsync(DeviceProfile profile, TimerRule rule)
    {
        var view = _hub.ViewOf(profile.Id);
        if (view is null) return (false, "这台现在没连着");
        if (!view.IsReady) return (false, "还没连上充电器");

        int mask = view.PortSwitch;
        int target = rule.Port is < 0 or > 3 ? 0 : mask & ~(1 << rule.Port);
        var r = await view.SetPortSwitchAsync(target).ConfigureAwait(false);
        return (r.Ok, r.Error ?? "");
    }
}

/// <summary>
/// 「到点关掉输出」的调度器（0.6.1）。由 TrayApp 的 100ms 定时器按秒闸门驱动，
/// 每秒过一遍所有设备上存着的 <see cref="TimerRule"/>。
///
/// 三条必须记住的行为：
/// 1. 时间基准是墙钟（<c>DateTime.Now</c>），不是 TickCount —— 睡眠时计数值停走，墙钟才靠谱；
/// 2. 睡过头 / 程序没开时，2 小时以内的补执行一次，超过 2 小时直接作废并弹气泡说明（别半夜突然断电）；
/// 3. 到点时没连上不算失败：挂着等（每 tick 重试），最多等 5 分钟，等不到再作废并弹气泡。
/// </summary>
internal sealed class TimerService
{
    private static readonly TimeSpan PendingLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LateLimit = TimeSpan.FromHours(2);

    private readonly Settings _settings;
    private readonly ITimerSink _sink;
    private readonly Action<string, string> _balloon;
    private readonly Dictionary<TimerRule, DateTime> _pending = new();   // 到点但还没连上

    /// <summary>最近一次「真去关」的后台任务（自测里要等它跑完才好断言）。</summary>
    private Task _lastRun = Task.CompletedTask;

    public TimerService(Settings settings, ITimerSink sink, Action<string, string> balloon)
    {
        _settings = settings;
        _sink = sink;
        _balloon = balloon;
    }

    /// <summary>等最后一次执行跑完（只有自测用得上；正常运行时它自己跑）。</summary>
    internal Task WaitIdle() => _lastRun;

    /// <summary>正在等连接的那几条（界面/日志用）。</summary>
    public int PendingCount
    {
        get { lock (_pending) return _pending.Count; }
    }

    /// <summary>每秒调一次。</summary>
    public void Tick(DateTime now)
    {
        foreach (var profile in _settings.Devices.ToArray())
        {
            if (profile.Timers.Count == 0) continue;
            foreach (var rule in profile.Timers.ToArray())
            {
                try { Consider(profile, rule, now); }
                catch (Exception ex) { LogSink.Write("[timer] tick: " + ex.Message); }
            }
        }
    }

    private void Consider(DeviceProfile profile, TimerRule rule, DateTime now)
    {
        // 每天重复的那条：今天已经执行过就不再执行（否则 5 分钟宽限窗里会连着响好几次）
        if (rule.Repeats && rule.LastFireUnix > 0)
        {
            var last = DateTimeOffset.FromUnixTimeSeconds(rule.LastFireUnix).LocalDateTime;
            if (last.Date == now.Date) return;
        }

        var due = rule.Due(now);
        if (due is null)
        {
            Drop(profile, rule);
            LogSink.Write("[timer] drop device=" + profile.DisplayName + " 过期没执行 " + rule.WhenLabel + " " + rule.WhatLabel);
            _balloon("有个定时没执行", profile.DisplayName + " 的「" + rule.WhenLabel + "」过去太久了，已经取消。");
            return;
        }
        if (due.Value > now) return;

        if (!_sink.CanRun(profile.Id))
        {
            DateTime since;
            lock (_pending)
            {
                if (!_pending.TryGetValue(rule, out since)) { _pending[rule] = now; since = now; }
            }
            if (now - since >= PendingLimit)
            {
                Drop(profile, rule);
                LogSink.Write("[timer] fail device=" + profile.DisplayName + " 等了 5 分钟还没连上，放弃 " + rule.WhenLabel);
                _balloon("定时关闭没执行", profile.DisplayName + " 一直没连上，这次算了。");
            }
            return;
        }

        Fire(profile, rule, now);
    }

    private void Fire(DeviceProfile profile, TimerRule rule, DateTime now)
    {
        lock (_pending) _pending.Remove(rule);

        rule.LastFireUnix = new DateTimeOffset(now).ToUnixTimeSeconds();
        if (!rule.Repeats) profile.Timers.Remove(rule);
        _settings.Save();

        string what = rule.WhatLabel;
        LogSink.Write("[timer] fire device=" + profile.DisplayName + " action=" + what + " when=" + rule.WhenLabel);
        _lastRun = Task.Run(async () =>
        {
            try
            {
                var (ok, err) = await _sink.ApplyAsync(profile, rule).ConfigureAwait(false);
                LogSink.Write("[timer] run device=" + profile.DisplayName + " action=" + what
                    + " ok=" + ok + (ok ? "" : " err=" + err));
                if (ok)
                    _balloon("定时关闭已执行", profile.DisplayName + " 已经" + what + "（" + rule.WhenLabel + "）。");
                else
                    _balloon("定时关闭没成功", profile.DisplayName + " " + what + " 失败：" + err);
            }
            catch (Exception ex)
            {
                LogSink.Write("[timer] run 异常: " + ex);
                _balloon("定时关闭没成功", profile.DisplayName + " 出错：" + ex.Message);
            }
        });
    }

    private void Drop(DeviceProfile profile, TimerRule rule)
    {
        lock (_pending) _pending.Remove(rule);
        if (profile.Timers.Remove(rule)) _settings.Save();
    }

    // ==================== 自测（不连真机） ====================

    /// <summary>纯内存自测：<c>--timer-selftest</c>。把 Due() 的时间算子和调度三条行为都跑一遍。</summary>
    internal static class SelfTest
    {
        public static int Run()
        {
            int bad = 0;
            void Check(bool ok, string what)
            {
                if (ok) return;
                bad++;
                LogSink.Write("[timer-selftest] 失败：" + what);
            }

            var now = new DateTime(2026, 11, 30, 21, 0, 0);

            // 1) 「N 分钟后」：按建立时刻 + N 算，跟 tick 的时刻无关
            var after = new TimerRule
            {
                Kind = "after",
                Minutes = 30,
                CreatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            };
            Check(after.Due(now) == now.AddMinutes(30), "after: 30 分钟后");
            Check(after.Due(now.AddMinutes(10)) == now.AddMinutes(30), "after: 中途算出来的时刻不变");
            Check(after.Due(now.AddHours(3)) is null, "after: 超过 2 小时应当作废");
            Check(after.Due(now.AddMinutes(30)) == now.AddMinutes(30), "after: 正点应当触发");
            Check(!after.Repeats, "after: 不重复");

            // 2) 「今天 22:30」一次性：时刻锚在建规则的那一刻，睡着了就作废，不会顺延到明天
            var at2230 = now.Date.AddHours(22).AddMinutes(30);
            var clock = new TimerRule
            {
                Kind = "clock",
                AtLocal = "22:30",
                CreatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            };
            Check(clock.Due(now) == at2230, "clock: 今天的 22:30");
            Check(clock.Due(at2230) == at2230, "clock: 正点触发");
            Check(clock.Due(now.Date.AddHours(23)) == at2230, "clock: 过了 1 小时还在宽限窗内（补执行）");
            Check(clock.Due(now.Date.AddDays(1).AddHours(3)) is null, "clock: 过了 2 小时作废");
            Check(clock.Due(now.Date.AddDays(5)) is null, "clock: 隔了好几天更要作废");
            Check(clock.WhenLabel == "22:30", "clock: 文案");

            // 3) 「每天 07:00」
            var daily = new TimerRule { Kind = "clock", AtLocal = "07:00", Daily = true };
            Check(daily.Due(now) == now.Date.AddDays(1).AddHours(7), "daily: 今天 07:00 已过就是明天");
            Check(daily.Due(now.Date.AddHours(6)) == now.Date.AddHours(7), "daily: 今天还没到就是今天");
            Check(daily.Repeats, "daily: 重复");

            // 4) 调度行为：没连上先挂着，连上了就执行并删掉
            var settings = new Settings();
            var profile = new DeviceProfile { Mac = "AA:BB:CC:DD:EE:FF", TokenHex = "00112233445566778899aabb" };
            var rule = new TimerRule
            {
                Kind = "after",
                Minutes = 1,
                CreatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            };
            profile.Timers.Add(rule);
            settings.Devices.Add(profile);

            var sink = new FakeSink { Ready = false };
            var svc = new TimerService(settings, sink, (_, _) => { });
            svc.Tick(now);                                  // 还没到点
            Check(sink.Applied == 0, "调度: 没到点不执行");

            svc.Tick(now.AddMinutes(1));                     // 到点了，但没连上
            Check(sink.Applied == 0, "调度: 没连上先等着");
            Check(svc.PendingCount == 1, "调度: 挂起计数");
            Check(profile.Timers.Count == 1, "调度: 挂着时规则还在");

            sink.Ready = true;
            svc.Tick(now.AddMinutes(2));                     // 连上了，补执行
            svc.WaitIdle().GetAwaiter().GetResult();          // 关的动作在后台跑，等它跑完再断言
            Check(sink.Applied == 1, "调度: 连上后补执行");
            Check(profile.Timers.Count == 0, "调度: 一次性规则执行完就删");
            Check(svc.PendingCount == 0, "调度: 挂起清空");
            Check(sink.LastPort == -1, "调度: 关全部口时传 -1");

            // 5) 挂 5 分钟还连不上就作废
            var p2 = new DeviceProfile { Mac = "AA:BB:CC:DD:EE:01", TokenHex = "00112233445566778899aabb" };
            p2.Timers.Add(new TimerRule
            {
                Kind = "after",
                Minutes = 1,
                CreatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            });
            settings.Devices.Add(p2);
            var sink2 = new FakeSink { Ready = false };
            var svc2 = new TimerService(settings, sink2, (_, _) => { });
            svc2.Tick(now.AddMinutes(1));
            svc2.Tick(now.AddMinutes(5));
            Check(p2.Timers.Count == 1, "调度: 5 分钟以内还留着");
            svc2.Tick(now.AddMinutes(6));
            Check(p2.Timers.Count == 0, "调度: 等不到就作废");

            LogSink.Write("[timer-selftest] " + (bad == 0 ? "ok 时间算子/挂起/补执行/作废 全过" : "failed " + bad));
            return bad == 0 ? 0 : 1;
        }

        private sealed class FakeSink : ITimerSink
        {
            public bool Ready;
            public int Applied;
            public int LastPort = int.MinValue;

            public bool CanRun(string deviceId) => Ready;

            public Task<(bool Ok, string Error)> ApplyAsync(DeviceProfile profile, TimerRule rule)
            {
                Applied++;
                LastPort = rule.Port;
                return Task.FromResult((true, ""));
            }
        }
    }
}
