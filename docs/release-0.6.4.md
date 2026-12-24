# 0.6.4 —— 高 DPI 下任务栏的「W」不再丢

> 这份是发 GitHub Release 用的正文草稿（中文），复制粘贴即可。英文见 [release-0.6.4.en.md](release-0.6.4.en.md)。

一句话：**修 issue #13——在 175% 这类高缩放屏幕上，任务栏功率到 10W 以上会把结尾的 `W` 丢掉；现在字号按像素算、放不下会自动缩一点，`14.1W`、`48.0W` 以及多台设备拼起来的长串都能完整显示。**

## 这次改了什么

### 1. 任务栏数字 ≥10W 时丢掉 `W`（issue #13，高 DPI）

- **现象**：[issue #13](https://github.com/Blank2007/cuktech-ultra-tray/issues/13) 反馈者（Windows 11）的 126×84 截图里，`8.1W` 正常，`14.1` 少了 `W`。
- **原因**：任务栏数字原来用「点」单位的 GDI+ 字体（`Segoe UI Bold 11pt × 缩放`）画进按物理像素创建的 DIB 内存位图。
  位图从屏幕继承 DPI，GDI+ 又把点字号按 DPI/96 乘了一遍——175% 缩放的屏上字号被放大两次：
  `14.1W`（5 个字符）量宽 153.8 px，超过 84 dip 窗口的 147 px；GDI+ 居中 + 不换行时会把放不下的**整个末尾字符**丢掉，
  所以 `14.1W` 只剩 `14.1`，而 4 个字符的 `8.1W`（127.2 px）刚好放得下，看起来就是「低于 10W 才有 W」。
- **改法**：
  - 任务栏数字改用**像素单位字体**（`GraphicsUnit.Pixel`，px = pt × 缩放 × 96 / 72），和 AOT 里其它自绘文字（`GdiText`）同一路线，不再被 GDI+ 二次放大；
    画字的 DIB 位图先 `SetResolution(96, 96)`，明确按 96 DPI 布局
  - 新增 `FitFontPx` 缩字号保险（两侧各留 2 px、最小 6 px）：窄窗口、四台设备拼成的长串（`12.3/12.3/12.3/…W`）都能缩到完整放下，`W` 不再被截掉
  - 旧的 WinForms 0.3.3 版 `TaskbarWidget.cs` 同一处一起改了
  - 回归：新增 `--taskbar-selftest`（7 组断言）并接进 `tools\check-ui.ps1`；`--render-taskbar` 新增 `--render-watts=` / `--render-width=` / `--render-dpi=`，方便复现高 DPI 渲染

### 验证

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| Windows AOT 构建 | `build.ps1 -Aot -Publish` | 通过（仅 lld-link LNK4099 调试信息警告） |
| 任务栏字体自检 | `CuktechTray.exe --standalone --taskbar-selftest` | `rc=0`，7 组断言全过（像素字体 / 96 与 168 dpi 量宽墨迹一致 / 单台 7 缩放 × 7 宽度 × 10 个数值不缩字号且放得下 / 多台 5 串拟合 / 175% 下 `14.1W`·`8.1W` 含 W / 4 台长串缩字号含 W） |
| 定时器自测 | `--standalone --timer-selftest` | `rc=0`，`ok 时间算子/挂起/补执行/作废/重试/单口 全过` |
| 多设备/贴边自测 | `--standalone --multi-selftest` | `rc=0`，`ok 迁移/唯一键/名字/Primary/AddOrUpdate/任务栏串/贴边 全过` |
| 安装目录自测 | `--standalone --install-selftest` | `rc=0`，11 条全过 |
| 真机连通自测 | `--standalone --selftest` | AOT 自查全过；本机没插充电器，蓝牙连接段 3 次扫描扫不到设备（`rc=1`） |
| 界面回归 | `tools\check-ui.ps1 -StrictHash` | `UI CHECKS OK (27 hit rects, 121 placement rows, 23 shots, pixel hashes compared)` |
| 175% 渲染复现 | `--standalone --render-taskbar --render-watts=14.1 --render-scale=1.75 --render-dpi=168 --render-height=84` | 147×84 的图完整显示 `14.1W`（`W` 在） |
| CI（tag `v0.6.4`） | GitHub Actions | Windows、Linux 两个 run 全绿；macOS 的 `core tests` 与 `build (universal)`（swift test / selftest / 截图 / 打包）通过，`release asset` job 在 runner 上卡住被取消，zip 由同一次 `build` job 的 artifact 手动上传 |

> 说明：本机主屏是 100% 缩放，175% 是用 `--render-taskbar` 模拟 168 DPI 渲染 + `--taskbar-selftest` 的墨迹检查验证的；
> 96 DPI 下除关于窗口里的版本号外，其余画面与旧基线逐像素一致（两张曲线图本来就随当前时间变化，不在哈希比较里）。
> 真机连接段这一轮没跑（没插充电器），本次改动不涉及蓝牙协议栈。

## 怎么升级

- **Windows**：托盘右键 →「检查更新」，或直接覆盖 `CuktechTray.exe`。配置不动（面板位置、任务栏数字位置与宽度、定时规则、浮球偏好都保留）
- **macOS**：这一版代码没改，同一份 Release 仍带 `CuktechTray-0.2.2-mac.zip`（解压替换旧 .app 即可）
- **Linux**：这一版代码没改，同一份 Release 仍带 `CuktechTray-0.1.0-linux-x64.tar.gz`

## 文件

| 文件 | 大小 | 说明 |
| --- | --- | --- |
| `CuktechTray-0.6.4-win.exe` | **11.2 MB**（11,747,328 字节） | Windows：绿色版 + 安装器二合一 |
| `CuktechTray-0.2.2-mac.zip` | **1.88 MB**（1,968,505 字节） | macOS：0.2.2 的 .app（universal，Apple Silicon 与 Intel 都跑） |
| `CuktechTray-0.1.0-linux-x64.tar.gz` | **39.3 MB**（41,221,553 字节） | Linux：0.1.0 自包含 x64 包（不用装 .NET） |

## 校验

```
文件   CuktechTray-0.6.4-win.exe  （本地 build 出来叫 CuktechTray.exe，同一个文件）
大小   11,747,328 字节
版本   0.6.4.0
SHA256 1F6DED5863ECC2E61B2E762EEBC7A93248F6762A1668DB22E18CB255DE9080CF
```

```
File   CuktechTray-0.2.2-mac.zip
Size   1,968,505 bytes
SHA256 1A78EF2AB132B1BBD71DE39135D7B7E20462433863EAA5732D768D1F353C1E17

File   CuktechTray-0.1.0-linux-x64.tar.gz
Size   41,221,553 bytes
SHA256 3BA8703519AA66063B5729D4189A06F99638D0BF10357A7D477816B4B07A9B27
```

三份产物的哈希都是从 Release 页面下载回来实测的。

> 说明：macOS 这份 zip 取同一次 tag 构建（`v0.6.4` 的 `macos.yml`）里 `build (universal)` job 上传的 artifact——该次 `release asset (mac zip)` job 在 runner 上卡住、24 分钟没有进展，取消后手动上传同一份产物；`build` 阶段的 swift test、selftest、截图和打包都通过。

## 系统要求

- Windows 10 2004（内部版本 19041）及以上，x64；不需要装运行时（NativeAOT 单文件）
- macOS 13 或更新，Apple Silicon 与 Intel 都行（universal）
- Linux x64，glibc 2.31+（Ubuntu 20.04 / Debian 11 及更新），需要 BlueZ 与一个托盘实现
- 硬件还是「酷态科 10 号 Ultra」充电器 + 蓝牙（BLE），最多四台

## 已知

- 本机主屏是 100% 缩放，没在真 175% 屏上看过：175% 的效果是模拟 168 DPI 渲染 + 自检墨迹验证的。装了 0.6.4 的反馈者如果还有问题，把截图/缩放比例发到 issue #13
- Windows 的 exe **没有代码签名**，首次运行会弹蓝色的「Windows 已保护你的电脑」，点「更多信息 → 仍要运行」即可
- macOS 的 .app 是 ad-hoc 签名，第一次打开要在「隐私与安全性」里点「仍要打开」
- 上一版（0.6.3）留下的已知项不变：面板消失的根因还没查到（现在会自愈并留日志）、贴边浮球在固定面板上不生效

## 致谢

- [@asdfg889](https://github.com/asdfg889)：issue #13 的两张截图和平台信息，正好对上 175% 缩放下的 GDI+ 截断
- [@kairui1108](https://github.com/kairui1108)：最早把酷态科 10 号 Ultra 的 BLE 协议写下来的两个项目
- [@editwe](https://github.com/editwe)、[@linglu114](https://github.com/linglu114)、[@a1287448852](https://github.com/a1287448852) 与所有提 issue、提 PR 的人
