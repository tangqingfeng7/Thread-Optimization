<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 8.0"/>
  <img src="https://img.shields.io/badge/Platform-Windows-0078D6?style=flat-square&logo=windows" alt="Windows"/>
  <img src="https://img.shields.io/badge/License-GPL-3.0-green?style=flat-square" alt="GPL 3.0 License"/>
</p>

# Thread Optimization - CPU 线程优化工具

> 一款专为 Windows 设计的进程 CPU 核心调度与亲和性管理工具，基于 Windows 原生拓扑与 L3 缓存 API 智能识别 Intel 混合架构、AMD 多 CCD 与 3D V-Cache 处理器，优化游戏与生产力应用的调度策略。

## <img src="https://img.shields.io/badge/-功能特性-blue?style=flat-square" alt="功能特性"/>

### <img src="https://img.shields.io/badge/-智能识别-6c5ce7?style=flat-square" alt="智能识别"/>
- **零 WMI 轻量启动**：直接通过注册表与 Windows 原生 `GetLogicalProcessorInformationEx` API 检测处理器信息与物理拓扑
- **Intel 混合架构**：通过真实能效等级（`EfficiencyClass`）自动区分 P 核与 E 核（兼容无超线程的 Core Ultra 200 系列及 3 级能效核心）
- **AMD 多 CCD / X3D 处理器**：读取系统 L3 缓存拓扑域，按真实 L3 容量差异（如 96 MB vs 32 MB）精准识别 3D V-Cache 核心与 CCD/CCX 分组
- **多处理器组支持**：兼容超过 64 逻辑核心（Processor Group > 1）的处理器拓扑与 CPU Sets 调度

### <img src="https://img.shields.io/badge/-核心调度-00b894?style=flat-square" alt="核心调度"/>
- **单进程 & 多进程组持续监控**：自动捕获新启动进程并实时清理已退出进程
- **优先核心**：通过 `SetThreadIdealProcessorEx` 为进程线程设置首选调度核心
- **进程优先级 & IO 优先级**：支持调整进程优先级、高 IO 优先级与子线程同步绑定
- **跨 NUMA 检测与优化**：展示 NUMA 节点拓扑，选核跨节点时自动预警并支持一键游戏节点优化

### <img src="https://img.shields.io/badge/-绑定模式-e17055?style=flat-square" alt="绑定模式"/>
| 模式 | 底层机制与说明 |
|------|------|
| 动态 | 使用 Windows **CPU Sets** 软亲和性（`SetProcessDefaultCpuSets`），引导系统在选定核心间弹性调度 |
| 静态 | 使用硬亲和性掩码（`SetProcessAffinityMask`）严格锁定在选定核心 |
| D2 | 覆盖选定核心并包含优先核心，同时通过 `SetThreadIdealProcessorEx` 指定首选核心 |
| D3 省电 | 启用 Windows **EcoQoS** 效率模式（`ProcessPowerThrottling`）与低 IO 优先级，优先使用能效核心 |
| 轮询 | 进程覆盖全部选定核心，将子线程的首选核心轮流分散至各个核心 |
| 负载均衡 | 通过 `NtQuerySystemInformation` 实时采样每核 CPU 负载，动态将线程引导至最空闲的核心 |

### <img src="https://img.shields.io/badge/-游戏库与配置管理-0984e3?style=flat-square" alt="游戏库与配置管理"/>
- **多平台游戏库扫描**：支持 Steam、Epic、Xbox、GOG、Ubisoft、EA、Battle.net、Riot、WeGame 等平台自动扫描，启动游戏自动应用预设核心策略
- **配置档案与导入/导出**：支持多套 JSON 配置文件保存、快速切换与迁移（配置统一存于 `%AppData%\ThreadOptimization\`）
- **快速预设**：游戏模式、省电模式、生产力模式、单 CCD 模式一键切换
- **系统托盘 & 单实例保护**：最小化驻留托盘、记住关闭行为、防止重复多开

## <img src="https://img.shields.io/badge/-支持的处理器-74b9ff?style=flat-square" alt="支持的处理器"/>

### Intel（第 12–14 代 & Core Ultra 100/200）

| 系列 | 典型型号 | 架构 |
|------|----------|------|
| 12 代 | i9-12900K, i7-12700K, i5-12600K | Alder Lake |
| 13 代 | i9-13900K, i7-13700K, i5-13600K | Raptor Lake |
| 14 代 | i9-14900K, i7-14700K, i5-14600K | Raptor Lake Refresh |
| Core Ultra 100 | Ultra 9 185H, Ultra 7 165H | Meteor Lake |
| Core Ultra 200 | Ultra 9 285K, Ultra 7 265K, Ultra 5 245K | Arrow Lake / Lunar Lake |

### AMD Ryzen

| 系列 | 典型型号 | 特性 |
|------|----------|------|
| 9000 / 9000X3D | 9950X3D, 9900X3D, 9800X3D, 9950X | Zen 5 (+ 3D V-Cache) |
| 7000 / 7000X3D | 7950X3D, 7900X3D, 7800X3D, 7950X | Zen 4 (+ 3D V-Cache) |
| 5000 / 5000X3D | 5950X, 5800X3D, 5700X3D | Zen 3 (+ 3D V-Cache) |
| Threadripper | 7980X, 7970X, 5995WX | HEDT / 多 CCD & NUMA |

## <img src="https://img.shields.io/badge/-核心颜色标识-a29bfe?style=flat-square" alt="核心颜色标识"/>

| 颜色 | 类型 | 说明 |
|:----:|------|------|
| <img src="https://img.shields.io/badge/-_-007AFF?style=flat-square" alt="蓝色"/> | P核 | Intel 性能核心 |
| <img src="https://img.shields.io/badge/-_-30D158?style=flat-square" alt="绿色"/> | E核 | Intel 能效核心 |
| <img src="https://img.shields.io/badge/-_-FF9F0A?style=flat-square" alt="橙色"/> | 3D | AMD 3D V-Cache 核心 |
| <img src="https://img.shields.io/badge/-_-BF5AF2?style=flat-square" alt="紫色"/> | 标准 | AMD 标准核心 |

## <img src="https://img.shields.io/badge/-安装与运行-55efc4?style=flat-square" alt="安装与运行"/>

### 系统要求
- Windows 10/11 (x64)
- [.NET 8.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- 管理员权限（修改其他进程亲和性、CPU Sets 与优先级需要）

### 快速开始
1. 下载最新 Release 或自行编译
2. **以管理员身份运行** `ThreadOptimization.exe`
3. 输入或浏览目标进程名（无需 `.exe` 后缀），或在游戏库扫描后保存游戏配置
4. 选择要分配的 CPU 核心与绑定模式
5. 点击「启动」开始持续监控

## <img src="https://img.shields.io/badge/-从源码编译-fab1a0?style=flat-square" alt="从源码编译"/>

### 环境准备
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或更高版本 SDK）
- Visual Studio 2022 / VS Code / Rider

### 命令行编译

```bash
# 克隆仓库
git clone https://github.com/tangqingfeng7/Thread-Optimization.git
cd Thread-Optimization

# 还原依赖并编译
dotnet build "Thread Optimization.sln" -c Release

# 发布为单文件可执行程序
dotnet publish "Thread Optimization/ThreadOptimization.csproj" -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## <img src="https://img.shields.io/badge/-项目结构-dfe6e9?style=flat-square" alt="项目结构"/>

```
Thread-Optimization/
├── Thread Optimization.sln          # 解决方案
└── Thread Optimization/
    ├── App.xaml / App.xaml.cs       # WPF 应用入口、单实例保护与异常日志
    ├── MainWindow.xaml              # 主界面
    ├── Converters/                  # 冻结画刷与值转换器
    ├── Models/                      # 配置、CPU核心、进程组、游戏与 NUMA 模型
    ├── Services/                    # 业务服务
    │   ├── AffinityService.cs       # CPU Sets / 亲和性 / EcoQoS / 负载采样与监控引擎
    │   ├── CpuService.cs            # 原生拓扑 & L3 缓存域识别
    │   ├── GameService.cs           # 多平台游戏库扫描与运行监控
    │   ├── MemoryService.cs         # 进程工作集与系统待机内存管理
    │   ├── NumaService.cs           # NUMA 节点拓扑与跨节点检查
    │   ├── ProcessService.cs        # 进程枚举与查询
    │   └── TrayService.cs           # 系统托盘管理
    ├── ViewModels/                  # MVVM ViewModel
    │   └── MainViewModel.cs
    ├── Views/                       # 进程选择器与关闭确认窗口
    └── Styles/                      # UI 样式
```

## <img src="https://img.shields.io/badge/-技术栈-636e72?style=flat-square" alt="技术栈"/>

| 组件 | 技术 |
|------|------|
| 框架 | .NET 8.0 + WPF |
| 架构 | MVVM |
| UI 工具包 | CommunityToolkit.Mvvm |
| 系统 API | Win32 API (`kernel32` / `ntdll` / `advapi32`) |

## <img src="https://img.shields.io/badge/-注意事项-d63031?style=flat-square" alt="注意事项"/>

1. **管理员权限**：修改其他进程的亲和性、CPU Sets、EcoQoS 与优先级必须以管理员身份运行
2. **反作弊与受保护进程**：部分内核级反作弊游戏或系统受保护进程会拒绝外部修改亲和性，状态栏会提示具体权限拦截原因
3. **异常日志**：未处理异常会自动记录至 `%AppData%\ThreadOptimization\error.log`

## <img src="https://img.shields.io/badge/-许可证-00cec9?style=flat-square" alt="许可证"/>

本项目采用 GNU General Public License v3.0 (GPL-3.0) 开源协议。

## <img src="https://img.shields.io/badge/-致谢-fd79a8?style=flat-square" alt="致谢"/>

- [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) 提供 MVVM 基础设施
