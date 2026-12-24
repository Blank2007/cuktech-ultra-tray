# issue #13 修复记录：高 DPI 下任务栏数字丢掉 `W`（2026-12-24）

- 仓库：`Blank2007/cuktech-ultra-tray`；基线提交 `4d98edf`（main）
- issue：[#13 任务栏的功率显示在低于10W时才会显示“W”，大于10W时不会显示“W”](https://github.com/Blank2007/cuktech-ultra-tray/issues/13)
  作者 [@asdfg889](https://github.com/asdfg889)，2026-12-23 创建，平台 Windows 11；两张 126×84 截图（`8.1W` 正常，`14.1` 少了 `W`）
- 版本：Windows 0.6.4（macOS 0.2.2 / Linux 0.1.0 代码未改）

## 复现与定位

1. 读 `src\CuktechTrayAot\TaskbarWindow.cs`：任务栏数字窗口 84 dip 宽（`BaseWidthDip=84`），用 `new Font("Segoe UI", pt=FontPt*_scale, Bold, GraphicsUnit.Point)`，
   `Redraw()` 在 `PaintLayered` 回调里 `g.DrawString(text, font, brush, new RectangleF(0, 0, cw, ch), fmt)`，`fmt` 居中 + `NoWrap`。
2. 用 dotnet 8 探针实测 GDI+（`tmp-issue13\gdiprobe`、`pixprobe`）：
   - 文本宽度超过布局矩形时，GDI+ 居中 + `NoWrap` 会**整段丢掉尾部字符**，不是裁一半：`14.1W` 在 100 px 矩形 → `14.1`，80 px → `14`，60 px → `1`
   - 普通位图 `SetResolution(168, 168)`（等价 175% 缩放高 DPI 屏）后：`new Font(..., 19.25pt, Point)` 时 `14.1W` 量宽 153.8 px，
     窗口 147 px（84 dip × 1.75）→ 只画 `14.1`；`8.1W` 量宽 127.2 px → 完整 4 段（含 `W`），与 issue 截图一致
   - 原因链：Wine/Windows 的 `GdipCreateBitmapFromScan0` 用屏幕 DPI 作为位图 DPI（`get_screen_resolution()`），`Graphics.FromImage(DIB bitmap)` 继承该 DPI，
     而 `GraphicsUnit.Point` 字体又按 `Dpi/96` 缩放 → 高 DPI 屏被二次放大
   - 对照：168 dpi 位图 + `GraphicsUnit.Pixel` 25.67 px（= 11 × 1.75 × 96 / 72）量宽 87.9 px、墨迹宽 76 px，与 96 dpi 完全一致（像素字体不随 Graphics DPI 缩放）
3. 反推反馈者截图：126×84 与 175% 缩放 84 dip（147 px，或 72 dip × 1.75 = 126 px）下的裁切吻合。

## 改动

- `src\CuktechTrayAot\TaskbarWindow.cs`
  - 删 `_font` / `Font2()`；新增 `FontPx(pt, scale)`、`CreateFont(px)`（`GraphicsUnit.Pixel`）、`FitFontPx(g, text, wantedPx, widthPx)`、`DrawText(...)`
  - `Redraw()` 走 `DrawText`：像素字号起点 `FontPx(FontPt, _scale)`，放不下按比例缩（最多 4 轮，两侧各留 `FitPaddingPx=2`，最小 `MinFontPx=6`）
  - `TaskbarPaint.PaintLayered` 在 `Graphics.FromImage` 前 `bmp.SetResolution(96, 96)`
  - `AutoWidthDip` 改 `internal`；文件尾新增 `TaskbarTextSelfCheck.Run()`（`--taskbar-selftest`）
- `src\CuktechTrayAot\Program.cs`
  - `--taskbar-selftest` 加入诊断白名单并在 `Real()` 分派；`--render-taskbar` 改走 `TaskbarWindow.DrawText` 并 `SetResolution(dpi, dpi)`，
    新增 `--render-watts=`（默认 6.0）、`--render-width=`（默认 84 dip）、`--render-dpi=`（默认 96，Clamp 48..384）
- `src\CuktechTray\TaskbarWidget.cs`（旧 WinForms 0.3.3 版）：同样改像素字体 + 循环拟合 + `SetResolution(96, 96)`
- `tools\check-ui.ps1`：`$runs` 末尾加 `taskbar-selftest`

## 测试

`--taskbar-selftest` 7 组断言：

1. `CreateFont` 为 Pixel 单位、25.67 px
2. 96 vs 168 dpi 位图量宽与墨迹一致；175% 84 dip = 147 px 下 `14.1W` / `8.1W` 量宽 ≤ 143
3. 单台 7 缩放 × 7 宽度 × 10 个数值不缩字号，且量宽 ≤ 窗宽 − 4
4. 多台 5 串按 `ClampWidth(max(req, AutoWidthDip(text)))` 有效宽拟合后量宽 ≤ 窗宽 − 4 且 ≥ 6 px
5. 墨迹渲染（LockBits 扫 alpha ≥ 8）验证单台 `W` 已画且不越界
6. 175% 147×84 下 `8.1W` / `14.1W` 96/168 dpi 墨迹一致，且 `W` 墨迹多 ≥ 8 px
7. 4 台串 `12.3/12.3/12.3/…W` 在 160 dip 触发缩字号、放得下、`W` 墨迹多 ≥ 4 px

## 验证结果

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| AOT 构建 | `build.ps1 -Aot -Publish` | 通过（仅 lld-link LNK4099 调试信息警告）；`out\CuktechTray.exe` 11,747,328 B |
| 任务栏字体自检 | `--standalone --taskbar-selftest` | `rc=0`，ok 全过 |
| 定时器自测 | `--standalone --timer-selftest` | `rc=0` |
| 多设备/贴边自测 | `--standalone --multi-selftest` | `rc=0` |
| 安装目录自测 | `--standalone --install-selftest` | `rc=0` |
| 真机连通自测 | `--standalone --selftest` | AOT 自查全过；本机没插充电器，蓝牙连接段扫不到设备（`rc=1`，环境限制） |
| 界面回归 | `tools\check-ui.ps1 -StrictHash` | `UI CHECKS OK (27 hit rects, 121 placement rows, 23 shots, pixel hashes compared)`；基线只刷新 `tmp-about.png`（版本号）与两张本就豁免的时间曲线图 |
| 175% 渲染复现 | `--render-taskbar --render-watts=14.1 --render-scale=1.75 --render-dpi=168 --render-height=84` | 147×84 图完整显示 `14.1W`；`8.1W` 同样完整 |

## 已知 / 未覆盖

- 本机主屏 100% 缩放，175% 是模拟 168 DPI 渲染 + 墨迹自检验证，未在真 175% 屏上肉眼确认；等 issue #13 反馈者安装 0.6.4 后确认
- 这轮没插充电器，真机连接段未跑；改动不涉及蓝牙协议栈
- 旧 WinForms 0.3.3 版只做了编译验证（`dotnet build src\CuktechTray\CuktechTray.csproj -c Release`），未单独跑该版的界面回归
- macOS / Linux 未改代码