# MagnetometerSystem

[![最新版本](https://img.shields.io/github/v/release/YIALU/MagnetometerSystem?label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC)](https://github.com/YIALU/MagnetometerSystem/releases/latest)
[![Windows CI](https://github.com/YIALU/MagnetometerSystem/actions/workflows/windows-ci.yml/badge.svg?branch=master)](https://github.com/YIALU/MagnetometerSystem/actions/workflows/windows-ci.yml)
[![许可证](https://img.shields.io/github/license/YIALU/MagnetometerSystem?label=%E8%AE%B8%E5%8F%AF%E8%AF%81)](LICENSE)

[English](README.en.md) · [下载最新版本](https://github.com/YIALU/MagnetometerSystem/releases/latest) · **[快速上手教程](docs/快速上手.md)** · [使用说明](docs/使用说明.md) · [更新记录](docs/变更日志.md)

**MagnetometerSystem 是面向日常调试与实验记录的通用磁力仪上位机。** 通过串口或 TCP 连接设备，按用户定义的通信协议接收数据，自动保存原始读数，并实时绘制曲线。

项目以**协议可定制、数据可保存、曲线可观察**为核心。通道数量、名称和单位由协议配置，便于接入不同的数据格式，也可以同时观察磁场、温度及其他辅助通道。数据改正和高级分析作为可选工具，按需要使用。

> **第一次使用？** 看 [快速上手教程](docs/快速上手.md)，配截图分四步讲清：选择或配置协议 → 连接设备 → 使用曲线 → 导出数据。

![曲线界面：顶部是数据链路条，按通道分图显示 X、Y、Z 三轴磁场](docs/images/01-replay.png)

## 界面预览

| 数据：会话列表、通道与导出 CSV | 分析：噪声与漂移 | 校正：正交度校正向导 |
| --- | --- | --- |
| ![数据页](docs/images/02-data.png) | ![分析页](docs/images/03-analysis.png) | ![校正页](docs/images/04-calibration.png) |

截图使用模拟器生成的三轴数据（回放已保存会话），采集时的曲线界面与此相同。

## 主要功能

- **连接与协议**：串口或 TCP 连接。ASCII 与二进制协议可配置字段映射、帧结构、字节序、缩放、校验和通道单位，协议可导入、导出为 JSON。按协议关联的命令组填写参数发送命令，也可自由发送 ASCII / HEX。
- **可靠记录**：连接前准备会话，原始读数（协议解析后、校正前的值）自动保存到本地数据库。暂停显示、折叠面板或切换页面都不影响保存；断开和退出时等待最后一批写入完成，保存失败会停止接收并提示，修复后可重试已接纳的读数。故障后仍有字节未接纳时，主窗口会提示原始报文是否已保留，重试成功后也会保留这条提示。
- **原始报文**在连接设置中默认开启。程序先写入设备发来的字节和块索引，再按协议解析。应答、坏帧和半帧也会原样保留。关闭后只保存有效读数，尽力写入一份小登记供数据页显示“未开启”，无法从读数找回原始报文。
- **实时曲线**：单图叠加或多图分列，温度等不同单位的通道使用独立坐标轴。可调整通道显示、颜色、顺序和显示偏移，添加总场、梯度及公式计算通道，并使用滚动统计、区间统计和显示滤波。
- **读数时间**取自收齐这一帧的时刻。同一块里的多条读数按顺序相隔 0.1 微秒。CTMBS 沿用设备时分秒。TCP 重连后沿用同一会话，断线前后的半帧分开处理。
- **通信诊断**：窗口顶部的数据链路条始终显示 接收 → 解析 → 保存 三段计数与实测频率。原始报文逐帧给出解析结论和拒收原因，不连接设备也可用当前协议试解析一段数据；命令收发记录写明应答判定与耗时。
- **数据管理**：浏览已保存的会话，按记录时间回放（连接期间不可用），按时间、通道和精度导出 CSV；对已保存会话分析噪声、漂移与数据质量。
- **可选改正**：正交度拟合参数按需用于实时或历史数据，原始值始终保留。两路同步三轴可选[双探头联合校正](docs/使用说明.md#双探头联合校正)，按原点号检查对齐前后差值，在手动向导里单独重采异常姿态。偏移 / 增益页目前只保存和管理参数，采集、曲线和导出都不会套用。
- **反馈与建议**：程序内匿名提交问题和需求，无需登录；姓名、联系方式选填，可附带去掉用户名和计算机名的程序日志，这些都仅供维护者查看。

各项操作细节见[使用说明](docs/使用说明.md)。

## 下载与运行

支持 **Windows 10/11 x64**。发布包自带 .NET 8 运行时，解压或安装后即可使用。

从 [GitHub Releases](https://github.com/YIALU/MagnetometerSystem/releases/latest) 或 [Gitee 发行版](https://gitee.com/yialu/MagnetometerSystem/releases) 下载最新版本。每个版本提供三个文件：

| 文件 | 使用方式 |
| --- | --- |
| `MagnetometerSystem-v<版本号>-setup.exe` | 安装版：运行安装程序后启动应用 |
| `MagnetometerSystem-v<版本号>-portable-win-x64.zip` | 便携版：解压后运行 `MagnetometerSystem.App.exe` |
| `SHA256SUMS.txt` | 校验下载的安装包或便携包 |

程序支持 GitHub / Gitee 双平台更新，在「系统设置 → 软件更新」中选择自动或指定平台；发现新版本只会提示，点击“下载更新”后才开始下载和安装。正在使用的版本可在「关于」窗口查看，各版本变化见[更新记录](docs/变更日志.md)。

### 数据存放位置

| 内容 | 位置 |
| --- | --- |
| 采集数据库 | 程序目录下的 `data\magnetometer.db`；目录不可写时为 `%LOCALAPPDATA%\MagnetometerSystem\magnetometer.db` |
| 原始报文 | 实际数据库旁的 `raw/年月日-时分秒_会话编号/`，可另选目录。位置登记在数据库旁的 `raw-catalog` |
| 程序日志 | 程序目录下的 `logs`；目录不可写时为 `%LOCALAPPDATA%\MagnetometerSystem\logs` |

实际使用的路径可在「系统设置」中查看并打开所在文件夹。升级、迁移或重装前先关闭程序并备份数据库文件。覆盖升级（安装版自动更新，或便携版解压覆盖原目录）不会动 `data` 文件夹；便携版若解压到新文件夹，需把旧目录的 `data` 一起拷过去。v0.6.16 之前的版本把数据库放在 `%LOCALAPPDATA%\MagnetometerSystem`，新版首次启动会自动复制到 `data`，旧文件保留不删；迁移后请不要再运行旧版本，旧版本写入的数据不会出现在新版本中。卸载安装版时会询问是否删除测量数据库和库内配置，默认保留。安装、更新、卸载和删除会话均保留原始报文和位置登记。备份请带上整个数据目录及另选的报文目录，报文不会随匿名反馈上传。

### 查看和保护原始报文

在「连接」页选择已有的保存目录。开始前程序会试写、检查可用空间，并提醒移动盘、网络盘和 FAT32 单文件 4 GB 限制。空间不足可确认后继续。采集中低于 1 GiB 或按近期速率不足 30 分钟时提醒，低于 256 MiB 再提醒一次。程序会继续采集，写满后才停，最后一批读数可能存不下。

原始报文写入失败会立即停收，主窗口区分没有写入和未确认刷盘的字节。数据库也写不进去时，**不要关闭软件，腾出空间后点「重试写入」**。程序优先提交内存中的读数，再尝试补齐帧索引。仅清单未更新不阻止退出。详见[空间估算和故障处理](docs/使用说明.md#保存原始报文)。

每秒或累计 4 MiB、断线和停止时，程序会请求刷盘。已写入和已确认刷盘分开显示，突然断电可能丢失尚未刷盘的部分。可在「数据」页查看会话对应的原始报文目录，协议快照和索引请与报文一起保存。

### 离线还原与异常恢复

在「数据」页选择会话后点「离线还原」，也可以直接「打开原始报文目录」。只要保留了记录目录，即使换了电脑、删除了会话或采集时没有解出有效读数，也能用协议快照或临时修改的协议重新解析。可核对拒收原因、定位原文并另存 CSV。原始报文、会话和改正结果保持不变。

程序启动时轻查已知目录，打开后才逐块校验。异常退出的记录保留异常标记。只有通过校验的连续范围进入还原，缺时间索引的尾部只能看 HEX 和转义文本。详见[离线还原与异常恢复](docs/使用说明.md#离线还原与异常恢复)。

## 快速上手

完整步骤和截图见 **[快速上手教程](docs/快速上手.md)**，日常采集只需要四步：

1. **[选择或配置协议](docs/快速上手.md#第-1-步选择或配置协议)**：在「连接」页的协议库中载入预设或已保存的协议，按设备输出调整字段、通道名称和单位；可先用“解析测试”粘贴一段数据核对。
2. **[连接设备](docs/快速上手.md#第-2-步连接设备并开始采集)**：选择串口或 TCP 并填写参数，点「连接并开始保存」，在顶部链路条确认 接收 → 解析 → 保存 都在增长。
3. **[使用曲线](docs/快速上手.md#第-3-步使用曲线)**：在「采集」页切换单图 / 多图、调整时间窗口和纵轴，用右侧面板选择通道、查看统计和区间。暂停显示不影响保存。
4. **[导出数据](docs/快速上手.md#第-4-步导出数据)**：停止并等待尾批保存完成后，在「数据」页选择会话，按时间、通道和精度导出 CSV。

命令发送、历史回放、噪声分析和校正属于[进阶功能](docs/快速上手.md#进阶功能)，详见[使用说明](docs/使用说明.md)。

### 没有设备时试用

- **解析测试**：不连接设备，在「连接」页的“解析测试”中粘贴一段数据，用当前协议试解析，查看每帧的解析结论和拒收原因，适合核对协议配置。
- **模拟数据**：用 [`tools/serial_simulator`](tools/serial_simulator/README.md)（需要 Python 和一对虚拟串口）按协议配置持续发送数据帧，体验接收、保存、绘图和回放的完整流程。模拟数据只用于熟悉软件和联调，不能代替真实设备验收。

## 源码开发

使用 **.NET 8、WPF、CommunityToolkit.Mvvm、ScottPlot 和 SQLite**。源码构建需要 Windows 与 .NET 8 SDK；使用 Visual Studio 时安装“.NET 桌面开发”工作负载。

在仓库根目录运行：

```powershell
dotnet restore MagnetometerSystem.sln
dotnet build MagnetometerSystem.sln -c Debug
dotnet run --project src/MagnetometerSystem.App/MagnetometerSystem.App.csproj
dotnet test MagnetometerSystem.sln -c Debug --no-build -m:1
```

`src/MagnetometerSystem.App` 为桌面界面，[`Core/Acquisition`](src/MagnetometerSystem.Core/Acquisition) 负责从连接、分段接收到保存和停止的全过程，可独立于界面运行，协议、通信与计算也在 `Core`，`Infrastructure` 为数据库、配置与导出；测试位于 `tests`。手动联调可用上面的串口模拟器；根目录的 `magnetometer_test.py` 是早期的命令行发送脚本，用法见[测试与验收](docs/testing-and-acceptance.md)。

## 项目文档

- [快速上手教程](docs/快速上手.md)：协议、连接、曲线与导出的图文步骤。
- [使用说明](docs/使用说明.md)：配置、数据管理、校正及问题排查。
- [协议校验与通道单位](docs/协议校验与单位.md)：校验设置、预设协议与单位说明。
- [采集架构与数据流](docs/采集架构与数据流.md) 图解采集、原始报文、离线还原和异常处理。实时采集时可查询、改正和导出历史数据。回放和定位要等连接结束且读数保存完成。
- [v0.7.3 整体验收](docs/testing-and-acceptance.md#整体验收)列出逐字节核对、故障重试、并发和性能测试，单列实体设备待验项。
- [测试与验收](docs/testing-and-acceptance.md)：测试方法、验证记录与设备验收。
- [发布流程](docs/发布流程.md)：版本管理与打包。
- [反馈服务说明](docs/feedback-deployment.md)：匿名反馈服务的部署与维护。
- [贡献指南](CONTRIBUTING.md)：提交、PR 与审查流程。
- [AGENTS.md](AGENTS.md)：Agent 工程入口与开发约束。
- [早期计划与任务书](docs/archive/README.md)：00～18 号旧计划和 TASK 文档，仅作历史参考，不代表当前功能或验证状态。

## 问题反馈

- **程序内反馈**：在主窗口状态栏或「关于」窗口打开「反馈与建议」，匿名提交，无需 GitHub 账号；可选附带已去掉用户名和计算机名的最近日志。
- **GitHub Issues**：有 GitHub 账号时，也可以直接在 [Issues](https://github.com/YIALU/MagnetometerSystem/issues) 提交。

报告问题时请写明程序版本、复现步骤、连接参数和协议 JSON，必要时附上一段收发报文。

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 发布。
