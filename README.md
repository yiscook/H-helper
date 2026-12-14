# H-Helper

HONOR MagicBook 上的性能与显卡管理工具：性能档位、自定义风扇、显卡模式、屏幕刷新率与独显频率上限、充电上限、驱动更新。不依赖荣耀电脑管家，自己不安装任何驱动或服务，面板上点选的设置直接下发到硬件。

<p>
  <img src="docs/images/panel-performance-light.png" alt="性能页，浅色主题" width="320">
  <img src="docs/images/panel-performance-dark.png" alt="性能页，深色主题" width="320">
</p>

## 功能

| 功能 | 做什么 |
|---|---|
| 性能档位 | 静音、均衡、性能、Turbo 四档，一键切换固件的性能模式、Windows 电源滑块和一组处理器电源设置。每个档位的构成可以自定义 |
| 自定义风扇 | 在固件的 HUNTER 模式下，选用 EC 内置的五张智能风扇曲线之一 |
| 显卡模式 | 集显、混合、独显直出之间切换，管理独显的弹出与接入 |
| 屏幕刷新率 | 按内屏实际支持的刷新率切换；电池供电时可以自动降到最低一档 |
| 独显频率上限 | 用滑条限制 RTX 4060 负载时的最高核心频率，功耗墙只读显示 |
| 充电上限 | 70%、90%、100% 三档，写入 BIOS，断电后仍然有效 |
| 驱动更新 | 列出本机在位的驱动与固件及各自版本，向荣耀的更新服务器检查、下载、校验后安装；固件类只提示 |
| 监测 | 处理器温度与封装功耗、独显温度、功耗、频率与负载、电池与适配器功率、固件性能模式，每秒刷新 |

面板驻留托盘，可以开机自启。外观有浅色、深色两套，默认跟随系统，重点色可以自定义。

## 界面

窗口固定 640×900，贴在任务栏右上方。三个页签共用顶部的状态条。

<p>
  <img src="docs/images/panel-drivers-light.png" alt="驱动更新页，浅色主题" width="320">
  <img src="docs/images/panel-drivers-dark.png" alt="驱动更新页，深色主题" width="320">
</p>
<p>
  <img src="docs/images/panel-settings-light.png" alt="设置页，浅色主题" width="320">
  <img src="docs/images/panel-settings-dark.png" alt="设置页，深色主题" width="320">
</p>

## 适用机型

硬件接口只在 **HONOR MagicBook（DRA-XX，Intel Core Ultra 7 155H + RTX 4060 Laptop GPU）** 上验证过，驱动更新用的清单也只有这一种机型。换机型不能用。

它用到机器上随出厂驱动装好的两个荣耀组件：OSD 组件负责显示切换档位时的原厂屏幕提示，`OS2SOC` 驱动用来读处理器封装功耗。它们不在时，对应的两项不可用，其余功能不受影响。

## 获取与运行

在 [Releases](https://github.com/yiscook/H-helper/releases/latest) 下载安装包 `H-Helper-setup-<版本>.exe`，它自带运行时，装到 `C:\Program Files\H-Helper`。也可以按下面“构建”一节自己生成免安装的单文件 `H-Helper.exe`，目标机器需要 .NET 10 Desktop Runtime。

双击启动后在托盘出现图标，单击图标打开面板。各类写入需要管理员权限：系统关闭 UAC 时启动即是管理员；开启 UAC 时，在设置页点“以管理员身份重启”。

配置在 `%LocalAppData%\H-Helper\config.json`，同目录下的 `log.txt` 记录每一步操作下发了什么、结果如何。

## 使用前要知道的

- **与荣耀电脑管家冲突。** 管家的两个性能进程会在电源事件后重新下发它自己的处理器电源设置，覆盖 H-Helper 的值。两者二选一。
- **切换显卡模式会中断正在使用独显的程序。** 默认会先弹出确认。
- **驱动更新的请求里带设备序列号。** 不想自动查，就在设置里关掉“启动后检查驱动更新”。
- **固件类更新只提示、不安装。** BIOS、固态硬盘、PD、触控板与摄像头的固件需要用官方工具更新。
- **程序没有数字签名。** Windows 第一次运行时会提示“已保护你的电脑”。

## 构建

需要 .NET 10 SDK，在仓库根目录执行：

```
dotnet build -c Release
dotnet publish -c Release -p:PublishSingleFile=true -p:SelfContained=false
```

发布产物在 `bin/Release/net10.0-windows/win-x64/publish/`。

## 源码结构

| 路径 | 内容 |
|---|---|
| `App.xaml.cs` | 入口：按命令行参数启动面板，或执行一次命令行任务 |
| `Services/` | 界面与命令行共用的功能入口。`HHelperHost` 按功能分出八个服务：档位、显卡模式、频率上限、显示、充电、驱动更新、设置、自动动作 |
| `Modes/` | 档位与显卡模式的切换流程 |
| `Core/` | 与固件、驱动、系统直接打交道：BIOS 方法通道、电源设置、NVIDIA 驱动接口、电池、显示，以及驱动更新的清单、下载校验与安装 |
| `UI/`、`Tray/` | 面板（三个页签，浅色与深色两套主题）与托盘图标 |
| `Config/` | 配置文件、日志、开机自启 |
| `SelfCheck.cs`、`WriteVerify.cs`、`PowerProbe.cs` | 通过命令行参数调用的三个工具：自检、可逆写验证、功耗测量 |

## 说明

H-Helper 不是荣耀或 NVIDIA 的官方工具，与两者没有关系。它对固件和显卡驱动的调用方式来自对二者的分析，其中切换内屏走线用的是 NVIDIA 驱动一个没有文档的接口。固件或驱动升级之后，这些调用可能失效；失效时操作会失败，原因写在面板和日志里。
