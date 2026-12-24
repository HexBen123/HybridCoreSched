# HybridCoreSched

面向 Intel 大小核处理器的 Windows 线程调度服务：轻负载线程优先用小核，重负载和前台程序按需用 P 核。

服务在后台运行，没有界面。它跟踪每个线程的负载，决定线程可以用哪些核心，具体调度仍由 Windows 完成。下文的“小核”包括 E 核和低功耗的 LPE 核。

## 功能

- 轻负载线程优先用小核，小核放不下的才放到 P 核
- 前台程序最忙的线程分到最快的 P 核，服务不再把其它线程放到这个核上
- 小核挤满时，把后台线程分流到 P 核，避免前台跟着排队
- 线程尽量回到原来的核心，或留在共享 L2 缓存的同一组小核，减少缓存失效
- 调度策略跟随 Windows 电源模式
- 不改线程优先级，不覆盖程序自己的 CPU Set，服务停止后线程放置全部还原

## 系统要求

- Windows 11（已自带所需的 .NET Framework）
- 同时有 P 核和小核的 Intel 处理器：12 代酷睿及以后的型号，包括 Core Ultra

## 安装

下面的脚本都要右键选择“以管理员身份运行”。

1. 从 [Releases](../../releases) 下载 `HybridCoreSched.zip`，解压到一个固定的文件夹。服务直接从这里运行，安装后不要移动。
2. 在控制面板的“电源选项”里确认当前电源计划是“平衡”。
3. 运行 `导入并锁定电源设置.bat`，写入调度需要的处理器电源设置，并防止其它软件改回。不用重启。
4. 运行 `安装服务.bat`。

更新：运行 `卸载服务.bat`，用新版文件覆盖，再运行 `导入并锁定电源设置.bat` 和 `安装服务.bat`。原来的配置会保留。

卸载：运行 `卸载服务.bat` 和 `解锁电源设置.bat`。解锁只是允许再次修改，不会把电源设置改回原值。

## 电源模式

在 Windows 设置里切换“电源模式”，调度策略随之改变。前台程序指当前焦点窗口所属的程序。

| 电源模式 | 前台程序 | 后台程序和服务 |
| --- | --- | --- |
| 最佳能效 | 小核负载超过 80% 才用 P 核 | 小核全部过载时才用 P 核 |
| 平衡 | 小核负载超过 60% 就用 P 核 | 单个线程超过小核容量的 80%，或小核全忙时用 P 核 |
| 最佳性能 | 首选 P 核，按能耗模型分配 | 单个线程超过小核容量的 80%，或小核全忙时用 P 核 |

平衡模式接通电源时，后台程序和服务的处理器能效设置与前台相同，不会被额外降频；使用电池时保持原来的省电设置。

Windows 游戏模式生效时按“最佳性能”处理，节电模式按“最佳能效”处理。

## 配置

服务第一次启动时，会在安装目录生成 `HybridCoreSched.ini`。文件里有每一项的详细说明，一般不用改。

| 配置项 | 默认 | 说明 |
| --- | --- | --- |
| `exclude` | 空 | 不参与调度的进程，例如 `obs64.exe;vmware-vmx.exe` |
| `alwaysBig` | 空 | 活跃线程始终放在 P 核的进程，写法同上 |
| `critical` | `on` | 给前台程序最忙的线程留出最快的 P 核 |
| `bigNoSmt` | `auto` | 前台线程不占用 P 核的第二个超线程，P 核都忙时改用 E 核 |
| `poolB` | `on` | P 核忙时，前台程序的其余线程可以用 E 核 |
| `pack` | `on` | 最佳能效模式下，把留在 P 核的轻负载线程收回小核 |
| `dynamic` | `on` | 调度总开关，关闭后只观察，不改线程放置 |
| `debug` | `off` | 输出运行状态，并在前台程序卡顿时保存快照 |
| `statusInterval` | `2000` | 状态文件的刷新间隔（毫秒） |

安装目录只有管理员能修改，编辑时要以管理员身份打开编辑器。改完后在管理员 PowerShell 里重启服务：

```powershell
Restart-Service HybridCoreSched
```

## 日志

日志也在安装目录：

- `HybridCoreSched.log`：运行日志
- `HybridCoreSched.status.txt`：运行状态，`debug=on` 时定期刷新
- `HybridCoreSched.hitch-NN.txt`：前台程序卡顿时的状态快照，`debug=on` 时生成

反馈问题时请附上运行日志和状态文件。状态文件里有正在运行的进程名，公开发布前请先看一遍。

## 工作原理

1. 启动时读取各核心的性能和缓存结构。
2. 通过 ETW 接收线程切换事件，用 PELT（Linux 内核的负载跟踪算法）估算每个线程的负载。
3. 大约每 50 毫秒决策一次，按负载、缓存分组和电源模式给线程选核心。
4. 用 CPU Set 限定线程可用的核心，用理想处理器让线程回到原来的 P 核。

## 从源码构建

需要 [.NET SDK](https://dotnet.microsoft.com/download)：

```sh
dotnet build HybridCoreSched.csproj -c Release
```

`tools/package.sh` 会编译并生成完整的安装包 `dist/HybridCoreSched.zip`，另外需要 zsh 和 Python 3。

## 参考

- Linux 内核：[能耗感知调度](https://docs.kernel.org/scheduler/sched-energy.html)、[容量感知调度](https://docs.kernel.org/scheduler/sched-capacity.html)
- Intel：[Optimizing Threading for Gaming Performance](https://www.intel.com/content/www/us/en/developer/articles/technical/optimizing-threading-for-gaming-performance.html)
- Microsoft：[CPU Sets](https://learn.microsoft.com/en-us/windows/win32/procthread/cpu-sets)

## 许可证

本项目以 [GPL-2.0-only](LICENSE) 许可证发布。

读取处理器信息用到的 [WinRing0](https://openlibsys.org/manual/WhatIsWinRing0.html) 来自 OpenLibSys.org，使用 [modified BSD 许可证](Deploy/WinRing0-LICENSE.txt)。
