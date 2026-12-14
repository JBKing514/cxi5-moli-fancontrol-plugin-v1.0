# FanControl.MoliEc

[FanControl](https://github.com/Rem0o/FanControl.Releases) 插件，用于 **Acer Chromebox CXI5（Google `Moli` / `Brask` 主板，已刷 MrChromebox Full UEFI BIOS）** 在 Windows 下读取 ChromeOS EC 传感器并接管风扇调速。

## 背景

Windows 下的 FanControl 依赖 LibreHardwareMonitor（LHM）访问硬件传感器。虽然 LHM 已内置 ChromeOS EC 的 PawnIO 模块（`LpcCrOSEC.bin`），但其主板白名单里没有 `Moli`，导致 CXI5 在 FanControl 中看不到 EC 温度、风扇转速，也无法控制风扇。

本插件直接通过 PawnIO 驱动加载 `LpcCrOSEC` 模块（运行时直接复用 FanControl 自带 `LibreHardwareMonitorLib.dll` 内嵌的签名模块，无需额外二进制文件），与 ChromeOS EC 通信并向 FanControl 注册温度、转速和占空比控制传感器。

## 功能与传感器列表

| 类型 | 名称 | Sensor ID | 来源 / 协议 |
| :--- | :--- | :--- | :--- |
| 温度 | `EC SSD` | `moli-ec/ssd-temp` | EC memmap `0x00`（`°C = raw + 200 - 273`，`>= 0xFC` 视为无效） |
| 温度 | `EC CPU VR` | `moli-ec/cpu-vr-temp` | EC memmap `0x01` |
| 温度 | `EC DIMM` | `moli-ec/dimm-temp` | EC memmap `0x02` |
| 转速 | `EC Fan` | `moli-ec/fan-rpm` | EC memmap `0x10-0x11`（小端 `uint16`，`0xFFFF` 无风扇，`0xFFFE` 停转归零） |
| 控制 | `EC Fan (duty)` | `moli-ec/fan-duty` | `EC_CMD_PWM_SET_FAN_DUTY (0x24 v0)`，`0–100%`；实现 `IPluginControlSensor2` 自动配对 `EC Fan` |

### 恢复 EC 自动温控（`Reset`）说明

在 ChromeOS EC 固件（`common/fan.c`）中：
- 下发 `duty = 0%` 会调用 `set_enabled(fan, 0)` 关闭风扇使能；
- 单独下发 `EC_CMD_THERMAL_AUTO_FAN_CTRL (0x52 v0)` 只会重新置位热控标志，**不会**重新 enable 风扇，导致风扇从 0% 恢复自动时可能卡死在停转状态（`0xFFFE`）。

因此本插件的 `Reset()` 会先发送 `EC_CMD_PWM_SET_FAN_TARGET_RPM (0x21 v0, rpm = 1)` 重新触发 `set_enabled(fan, 1)`，紧接着再发 `0x52 v0` 把控制权交回 EC 自动温控循环。

## 运行环境要求

- **硬件**：Acer Chromebox CXI5（Google `Moli`），MrChromebox Full UEFI BIOS
- **系统**：Windows 10 / 11 x64
- **软件**：
  - [FanControl](https://github.com/Rem0o/FanControl.Releases)（已在 v288 / .NET 10 验证）
  - **PawnIO 驱动**（FanControl 安装或首次启用底层硬件监控时会自带安装）
  - FanControl 需以管理员权限或 `FanControl Service` 模式运行（访问 `\\?\GLOBALROOT\Device\PawnIO` 需要提权）

## 安装方法

> **注意**：从 GitHub 下载 `.dll` 后，Windows 可能会添加「来自其他计算机」标记（`Zone.Identifier`），请先右键 `FanControl.MoliEc.dll` → **属性** → 勾选 **解除锁定（Unblock）** → 确定，否则 FanControl 会加载失败。

任选以下一种方式：

1. **通过 FanControl 界面安装（推荐）**
   - 打开 FanControl → 设置 / 传感器设置 → 插件 → 点击 **安装插件**；
   - 选择本仓库中的 `FanControl.MoliEc.dll`；
   - 刷新传感器或重启 FanControl。
2. **手动复制**
   - 将 `FanControl.MoliEc.dll` 复制到 FanControl 安装目录的 `Plugins\` 文件夹（默认 `C:\Program Files (x86)\FanControl\Plugins\`）；
   - 重启 FanControl。

> **命名规则提示**：FanControl 扫描插件时强制要求文件名满足 `FanControl.<Name>.dll`（必须以 `FanControl` 开头且为三段式命名），请勿随意改名。

## 从源码编译

无需安装 Visual Studio 或 .NET SDK，直接使用 Windows 自带的 .NET Framework `csc.exe` 即可编译：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

如果 FanControl 不在默认路径 `C:\Program Files (x86)\FanControl`，可通过参数指定：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -FanControlDir "D:\Tools\FanControl"
```

编译产物会直接输出为当前目录下的 `FanControl.MoliEc.dll`。

## 已知特性与注意事项

- **自动模式下的占空比读数**：Moli EC 未实现 `EC_CMD_PWM_GET_FAN_DUTY (0x27)`（返回 `-1`），因此在未启用手动控制或 `Reset()` 后，`EC Fan (duty)` 的百分比读数为 `null`（空白），属于正常现象；启用控制后显示当前下发的占空比。
- **睡眠 / 休眠唤醒**：ChromeOS EC 在 `HOOK_CHIPSET_RESUME` 时会自动切回 EC 自动温控。若唤醒后风扇未立即恢复自定义曲线，可在 FanControl 设置中开启唤醒后刷新/延迟刷新。
- **排错日志**：插件通过 `IPluginLogger` 输出以 `[MoliEc]` 为前缀的日志（包含 PawnIO 打开/加载状态及 Win32 错误码），加载异常时可直接在 FanControl 日志中排查。
- **其他 Chromebook / Chromebox 机型**：同属 ChromeOS EC（如部分 Brya / Brask 家族）且使用标准 EC memmap 的机型理论上也可兼容，但本插件的温度传感器名称（`SSD` / `CPU VR` / `DIMM`）与数量是按 Moli 实测结果硬编码的。

## 目录结构

```text
FanControl.MoliEc/
├── MoliEcFanControl.cs    # 插件源码（单文件，零外部 NuGet 依赖）
├── FanControl.MoliEc.dll  # 预编译插件 DLL
├── build.ps1              # 本地一键编译脚本
├── .gitignore
├── LICENSE                # MIT License
└── README.md
```

## License

[MIT](LICENSE)
