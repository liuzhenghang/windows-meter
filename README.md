# TaskbarMeter

在 Windows 11 / 10 任务栏「显示隐藏的图标」（那个 ⌃ 三角按钮）**左边**显示网速与功耗。

**不插电**——单行整机功耗 + 两行网速：

```
13.5 W │ ↑ 1.6 KB/s
       │ ↓ 368 B/s
```

**接电**——功耗列分两层：上层电源输入功率，下层电池充放电功率（充电绿、放电红）：

```
AC  ≈72.4 W │ ↑ 2.2 KB/s
BAT +36.1 W │ ↓ 5.7 KB/s
```

背景是**逐像素透明**的，只有文字浮在任务栏上（`screenshot-transparent.png`）：

![任务栏实拍](screenshot-transparent.png)

鼠标悬停还能看明细：悬停**功耗**区域显示当前整机功耗与各硬件功耗，悬停**网速**区域显示逐进程上传/下载前 10 名（按进程名合并）。
面板是独立的逐像素透明分层窗口，不抢焦点、不进任务栏，可滚轮或按住左键拖动滚动；鼠标离开约 0.3 秒后自动收起。

<img src="docs/hover-power.png" width="360" alt="功耗悬浮面板">
<img src="docs/hover-net.png" width="360" alt="网速悬浮面板">

## 资源占用（实测，非估算）

本机 i5-11320H / Win11 LTSC 26100 / 8 逻辑核。2026-12 复测（CPU 数字随系统负载波动）：

| 场景 | CPU（占单核） | 工作集 | GDI / USER 句柄 |
|---|---|---|---|
| 常态（无面板） | 3~5 ms/s（约 0.4%） | ~60 MB | 41 / 37 |
| 功耗面板打开 | ~25 ms/s（约 2.5%） | ~61 MB | 41~44 / 37 |
| 网速面板打开（1 Hz 进程采样） | ~60 ms/s（约 6%） | ~62 MB | 41 / 37 |

悬浮面板的额外开销只在面板打开时发生：网速面板每秒枚举一次进程并读取 `ProcessNetworkIoCounters`，
关闭面板立即停止；功耗面板只是每秒刷新一次内容。上面几次悬停/移开过程中句柄数保持不变。

常驻部分针对毫秒级开销做了几处设计：

- **网卡列表缓存 30 秒**：`GetAllNetworkInterfaces()` 每次枚举要 ~9 ms，1 Hz 采样下是最大的一笔开销（曾占 75%）。缓存后降到 0.5 ms/s。
- **任务栏 / 通知区域句柄缓存**：不再每秒 `FindWindow`，只在句柄失效时重新查找。
- **DPI 只查一次**：`GetDpiForWindow` 结果缓存，`WM_DPICHANGED` 时失效。
- **可见性判断 2 秒一次**：自动隐藏/全屏检测本来每秒 4~5 次系统调用。
- **底色取色 5 秒一次**（位置/主题变化时立即失效），并把"两侧颜色几乎相同时改用纯色填充"作为快路径。
- **内容没变不重绘**：文字拼签名，1 Hz 采样只有真正变化才触发重绘；另外每 15 秒强制重绘一次，保证换壁纸/任务栏变色时底色能跟上。
- **z 序**：被盖住时立刻顶回来，否则每 5 秒补一次。

> 60 MB 里大部分是 .NET/WinForms 的固有开销。硬性要求 20 MB 以内得换 C++/Rust 重写 UI 层。

## 背景：逐像素透明

默认背景是**真正透明**的：窗口用 `WS_EX_LAYERED` + `UpdateLayeredWindow` 按 per-pixel alpha 合成，
只有文字（和淡淡的标签、分隔线）不透明，任务栏自己的亚克力、渐变、壁纸都原样透出来，
不存在"盖一块取色色块"和接缝问题。

- 画布会先铺一层 alpha=1 的底色：肉眼不可见，但分层窗口是**按 alpha 命中测试**的，
  全透明像素会把鼠标消息透传给任务栏，右键菜单和拖动就失效了。
- 文字颜色会按**窗口两侧实际像素的亮度**自适应（5 秒判一次）：任务栏偏深就用浅字、
  偏浅就用深字。只靠系统主题猜颜色，在"浅色主题 + 深色壁纸"这类组合下会看不清。
- 文字改用 GDI+ 绘制（`AntiAliasGridFit`）而不是 GDI ClearType——逐像素透明没有"不透明底"，
  ClearType 的子像素渲染在这里没有意义；代价是比 GDI 略柔一点点。
- 想回到老行为：右键 →「背景」→「取色（对齐任务栏）」，或改 ini 的 `background=sampled`。

## 悬浮面板

- **功耗面板**：顶部是当前口径的整机数值与来源说明，下面逐行列出各硬件功耗，只列实际读到数据的部件。
  - 笔记本：电池、CPU 封装、内存（有 RAPL DRAM 时）、平台功耗计、其他硬件（标定基线）；
  - 台式机：CPU 封装、NVIDIA GPU、内存；平台功耗计如果可用，会作为“输入总功率”显示在顶部，不在明细里重复。
  - 电池行带 `+` / `−`，充电绿、放电红；标定基线带 `≈`。
- **网速面板**：分为“实时上传”“实时下载”两个分区，各取前 10 名。同一个 exe 的多个进程按**进程名合并**为一行，
  只有速率 > 0 才显示；行内是进程图标、文件名和速率（上行橙、下行绿，与贴条一致）。
- 逐进程网速使用 Windows 11 24H2（26100）起新增的 `ProcessNetworkIoCounters` 查询，只需要普通权限；
  更早的系统会在面板里明确提示不支持，不会显示假数据。受保护的系统进程读不到进度数据，会自然缺席。
- 采样只在网速面板可见时以 1 Hz 运行，面板关闭即停止；不需要管理员权限，也不给每个进程挂钩子。
- 列表超出可用高度时出现细滚动条，支持滚轮和按住左键拖动；面板不抢焦点，前台窗口（以及 Alt+Tab）不受影响。

## 已修复的问题

- **切换软件时贴条闪一下（自己隐藏又出现）**：
  - 全屏判断原来用 `GetWindowRect`，而最大化窗口的窗口矩形会把 DWM 隐形边框算进去；
  - 更主要的原因是 Alt+Tab / 任务视图 / 开始菜单 / 显示桌面这些 **shell 全屏覆盖层**被当成了"全屏应用"；
  - 现在改用 `DWMWA_EXTENDED_FRAME_BOUNDS`（可见边界）判断，并把 `TaskSwitcherWnd`、`MultitaskingViewFrame`、`XamlExplorerHostIslandWindow`、`Windows.UI.Core.CoreWindow`、`Progman`/`WorkerW` 等 shell 表面排除；
  - 再加不对称迟滞：被遮住立刻藏、恢复要连续两次判断（约 2 秒），避免单帧误判造成闪动；
  - 日志会记下触发原因：`visibility -> hidden (fullscreen class=XXX fg=0x...)`，真遇到漏网的可直接按类名补进名单。
- **全屏应用不隐藏**：收紧判断后反过来漏了真正的全屏。现在全屏判定有两条"或"关系的信号：
  1. `SHQueryUserNotificationState()` 返回 `QUNS_BUSY` / `QUNS_RUNNING_D3D_FULL_SCREEN` / `QUNS_PRESENTATION_MODE`（系统文档化的"全屏应用运行中"）；
  2. 前台窗口的 DWM 可见边界铺满整个显示器（兜住系统没标成全屏的边框全屏程序）。
  shell 表面优先排除，所以 Alt+Tab / 任务视图不会误触发（已用假全屏窗口 `tools\FullScreenProbe.exe` 和按住 Alt+Tab 各验证一次）。
- **右键贴条没有菜单**：`BuildMenu()` 原来只挂到了托盘图标上，贴条本体的 `ContextMenuStrip` 从未赋值——文档说"右键贴条"，点了没反应。已修复并用 `WM_CONTEXTMENU` 验证菜单能弹出。
- **日志会无限增长**：同一处错误现在前 3 次全记、之后每 100 次记一条；文件超过 2 MB 自动截断。
- **功耗计数器创建失败后永不重试**：开机早期或设备睡眠后 `PerformanceCounter` 可能创建失败，现在每分钟重试一次。
- **换壁纸后底色不刷新**：原来只在重绘时取色，内容稳定时可能一直不刷新；已加 15 秒强制刷新。

## 快速开始

```bat
build.cmd
bin\TaskbarMeter.exe
```

`build.cmd` 直接用系统自带的 `csc.exe` 编译，**不需要装 .NET SDK**。
装了 SDK 也可以用 `dotnet build -c Release`（走 `TaskbarMeter.csproj`）。

功耗口径的回归测试（不需要管理员、不写配置）：

```bat
tools\run-power-test.cmd
```

开机启动：已写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`（不需要管理员），
任务管理器「启动」页里能看到；右键菜单的「开机启动」可随时关掉。
注意这只记录 exe 的**绝对路径**，移动文件夹后需要重新勾选一次。

## 功耗的取值规则（重点）

这类软件最容易在"整机功耗"上编数字。本程序的规则是：**每个数字都标明来源，读不到就显示 `--`**。

### 自动识别笔记本 / 台式机

默认 `device_mode=auto`：检测到电池按笔记本处理，没有电池按台式机处理
（`GetSystemPowerStatus` / `CallNtPowerInformation` 的 `BatteryPresent`）。
带 UPS 的台式机可能被 Windows 报告成“有电池”，这时可以在 ini 里设 `device_mode=desktop` 强制按台式机处理；
`device_mode=laptop` 则强制按笔记本处理。修改后重启程序生效。

### 不插电

`整机功耗 = 电池放电功率`（`CallNtPowerInformation` / `SYSTEM_BATTERY_STATE.Rate`），
这是整机直流侧实测值，用主题文字色（浅色主题即黑字）单行显示，不带 ≈。

> 坑：`Rate` 文档写的是 `ULONG`，但固件在放电时返回**补码负数**（例如 `-11536` 表示放电 11.5 W）。
> 当成无符号读会变成 42 亿毫瓦，UI 上就会显示 `4294957.2 W`。

### 接电

两层分别来自两套数据：

| 层 | 含义 | 来源 | 性质 |
|---|---|---|---|
| 上层 `AC` | 适配器输入功率 | `系统自身耗电 + 电池净功率` | 计算值，含充电时标 ≈ |
| 下层 `BAT` | 电池充放电功率 | `SYSTEM_BATTERY_STATE.Rate` | 实测，充电绿 / 放电红 |

`系统自身耗电` 优先取平台功耗计，没有的话用 `CPU 封装 + 标定基线`。

**为什么上层常常带 ≈**：这台机器（以及绝大多数笔记本）**没有适配器输入功率计** ——
`Power Meter` 性能计数器在接电时读 0 W（不插电时它读的是电池侧功率）。
所以输入功率只能"系统耗电 + 电池功率"算出来，且没算适配器自身的转换损耗。

电池充电时，适配器输出 ≈ `系统耗电 + 充电功率`，这部分是两段实测相加；
误差主要来自两点：没算适配器转换损耗（通常 5~10%），以及基线未标定时缺少屏幕等部分。

### 插拔电源后的 `…`（为什么不是数字）

`ACLineStatus` 是**瞬间**翻转的（亮度、省电模式会立刻生效），
但电池功率来自 ACPI `_BST`，**由 EC 缓存上报**。本机实测：

```
22:32:25  拔电  ac=0 dis=1 rate=34608    ← 固件把切换前充电动的那一档原样报成放电
22:32:29  ...   rate=34608  cpu=3689     ← CPU 掉到 3.7 W，数字仍是 34.6 W
22:32:44  ...   rate=34608  cpu=3371     ← 19 秒里一个数没变
```

所以插拔后的头十几秒，固件给的是**上一状态的缓存值**（充电 30 W 被当成放电 34.6 W）。
程序的做法：翻转后先显示 `…`，等这个值真正变化（或超过 30 秒）才显示数字，并在日志里记一行：

```
battery rate settled after 21.4s -> 11424 mW (flip was 34608 mW)
```

这样就不会拿一个明知过期的瓦数冒充实时功耗。

> 注意：本机 `_BST` 平时也只每 10~20 秒刷新一次，所以稳态下这个数字本身就是"最近一次上报值"，
> 不会逐秒跳变。想更接近真实平均功耗，可以看 `RemainingCapacity` 的长期下降速率。

默认 `baseline_mw` 只是占位值，**程序在未标定时不会拿它去凑整机功耗**。

右键 →「标定整机基线」，按提示**拔掉电源适配器**，程序采样 20 秒取中位数：

```
基线 = 电池放电功率 − CPU 封装功耗
```

不插电时电池放电功率是整机实测，所以这个差值就是屏幕、内存、硬盘、风扇等
**非 CPU 部分**的真实功耗。标定后接电时的输入功率估算会准确得多。

### 台式机（无电池）

策略与笔记本不同，因为台式机没有电池放电功率这个“整机实测”锚点：

1. **优先读输入总功率**：`Power Meter` 性能计数器存在且读数有效时，直接显示为 `AC xx W`，
   这是整机实测值；顶部面板标注“输入总功率”和来源。
2. **没有整机功耗计时汇总全部可读硬件**：
   - CPU 封装：Intel RAPL `Energy Meter`（不需要管理员）；
   - NVIDIA GPU：动态加载 `nvml.dll`（或 NVIDIA NVSMI 目录下的 `nvml.dll`）读取功耗，
     多卡求和，60 秒重试一次，没有 NVIDIA 驱动就安静地跳过；Intel 核显已包含在 CPU 封装里，不再重复相加；
   - 内存：RAPL `dram` 实例（只有部分 Intel 平台提供）。
   
   只读到一个部件时直接显示该部件（如 `CPU 12.3 W`），不冒充整机；
   读到两个及以上时显示 `合计 ≈xx W`，来源写明“其余硬件无传感器”——主板、硬盘、风扇、AMD 独显等
   目前没有可用的免驱传感器。右键「功耗显示 → 仅 CPU 封装功耗」可强制只显示 CPU。
3. 全部读不到时显示 `--` / “无可用功耗数据源”。

> 想要台式机真正的墙上瓦数，还是只有墙插功率计、带功耗上报的 UPS 或 HWiNFO 共享内存这几条路。

## 为什么这样实现（Win11 任务栏的现实）

- **DeskBand（`IDeskBand`）在 Windows 11 被删了**，官方没有替代品。
- 把窗口 `SetParent` 成 `Shell_TrayWnd` 的子窗口：Win10 能用，
  **Win11 会被任务栏自己的 XAML 内容（`Windows.UI.Composition.DesktopWindowContentBridge`）盖住**，
  本机实测确认（窗口可见、`IsWindowVisible=true`，屏幕上什么都不显示）。
- 所以走**顶层覆盖窗口**：`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`，
  每秒跟随 `Shell_TrayWnd` 几何，压在最上层。ElevenClock / TrafficMonitor 是同一条路。
- 水平锚点用 `TrayNotifyWnd` 的**左边界**——Win11 里它正好就是 ⌃ 三角的位置。

代价：覆盖层**不占位**，会盖住正下方的任务栏图标。所以默认与三角留 12 px，
可拖动贴条或用菜单左右移；任务栏自动隐藏、前台全屏时自动隐藏。

## 配置

改完重启程序生效（位置偏移、开关类即时生效）。文件：`%APPDATA%\TaskbarMeter\settings.ini`

| 键 | 默认 | 说明 |
|---|---|---|
| `layout` | `auto` | `auto` / `one-line` / `two-line` |
| `dock_mode` | `overlay` | `overlay`（Win11 用）/ `child`（Win10 用） |
| `background` | `transparent` | `transparent` 逐像素透明 / `sampled` 从任务栏取色铺底 |
| `offset_px` / `gap_px` | `0` / `12` | 水平偏移 / 与三角按钮间距 |
| `font_size_pt_x10` | `100` | 字号 ×10，即 100 = 10pt |
| `color_up` / `color_down` | `#F0850C` / `#1F9E4A` | 上行橙 / 下行绿 |
| `color_battery_charge` | `#1F9E4A` | 接电时电池充电（绿） |
| `color_battery_discharge` | `#E03131` | 接电时电池放电（红） |
| `text_light` / `text_dark` | | 亮/暗主题下的文字色 |
| `power_color` | `neutral` | `neutral` 跟随文字色 / `level` 按功耗区间变色 |
| `power_mode` | `auto` | `auto` / `cpu`（永远只显示 CPU 封装） |
| `device_mode` | `auto` | `auto` 按电池自动判断 / `desktop` 强制按台式机 / `laptop` 强制按笔记本 |
| `baseline_mw` / `baseline_calibrated` | `9000` / `0` | 标定结果，由程序写入 |

排障日志：`%LOCALAPPDATA%\TaskbarMeter\log.txt`，只记低频事件——
启动与配置、供电切换、电池功率结算、隐藏原因、基线标定、异常（限流）。
调试期的每秒埋点（耗时统计、逐秒 trace、采样计数）已全部移除，稳态下日志一分钟不会多出一行。

## 目录结构

```
TaskbarMeter/
├─ build.cmd / build.ps1      用系统自带 csc.exe 构建（无需 SDK）
├─ TaskbarMeter.csproj        可选：装了 .NET SDK 时用
├─ src/
│  ├─ Program.cs              入口、单实例、DPI 感知、--shot/--dump 诊断
│  ├─ MeterWindow.cs          贴条窗口：锚点定位、覆盖层、绘制、菜单、标定
│  ├─ Native.cs               Win32 声明
│  ├─ Sampler.cs              1 Hz 采样合成（离电/接电两套口径）
│  ├─ PowerCalculator.cs      功耗口径纯逻辑（笔记本 / 台式机），可单测
│  ├─ PowerMonitor.cs         功耗数据源 + 有符号电池功率 + DRAM
│  ├─ GpuPowerReader.cs       NVIDIA NVML 动态加载（失败静默、60 秒重试）
│  ├─ NetworkMonitor.cs       网速（累计差 + 网卡列表缓存）
│  ├─ ProcessNetworkMonitor.cs 逐进程网速（Win11 24H2+，仅面板打开时采样）
│  ├─ InfoPopup.cs            悬停面板（分层窗口、滚动、硬件徽标）
│  ├─ Settings.cs / Sample.cs ini 配置 / 采样结果
│  ├─ IconFactory.cs          运行时画托盘图标
│  ├─ Diagnostics.cs          截屏 / 窗口树转储
│  └─ Log.cs                  日志
├─ tools/PowerCalcTest.cs     功耗口径回归测试（csc 直接编译）
├─ tools/run-power-test.cmd   一键编译并运行上面的测试
├─ docs/hover-*.png           悬停面板截图（README 使用）
└─ bin/TaskbarMeter.exe       产物（约 95 KB）
```

## 诊断参数

```bat
TaskbarMeter.exe --dump                     :: 打印任务栏窗口树，确认锚点
TaskbarMeter.exe --shot out.png --tray      :: 截取任务栏右半部分
```

## 已知限制

- 覆盖层不占位；正下方有图标时会被遮住，需要 `gap_px` / 拖动避让。
- 笔记本普遍没有适配器输入功率计，`AC` 行只能估算；台式机没有整机功耗计时时只能汇总 CPU / NVIDIA GPU / DRAM，AMD 独显、主板、硬盘、风扇没有可用传感器。
- 带 UPS 的台式机可能被自动识别为笔记本；需要手动把 `device_mode` 设为 `desktop`。
- 逐进程网速只在 Windows 11 24H2 及以上可用；面板按 exe 文件名合并进程，受保护进程可能读不到数据。
- 只锚定主任务栏，多显示器各自任务栏未处理。
- 未签名 exe，首次运行可能被 SmartScreen 拦一下。
