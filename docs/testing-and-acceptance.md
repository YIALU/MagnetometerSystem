# 测试与验收

本文说明如何验证“协议接入 → 接收 → 解析 → 自动保存 → 绘图/可选校正 → 导出”和“命令 → 实际写出 → 响应”的业务主线。**测试是否完整应按场景与证据判断，不能只看通过数量或代码覆盖率。**

## 验证层次

| 层次 | 验证内容 | 不能证明的内容 |
| --- | --- | --- |
| Core 单元测试 | 解析、帧构造、通道索引、校验、计算、原始值保护 | 串口真的打开、字节真的传输、UI/保存生命周期正确 |
| Infrastructure 集成测试 | 临时 SQLite、会话/读数、配置、CSV 文件内容 | App 是否及时创建/结束会话、连接中断后是否刷完尾批 |
| 业务链路 + TCP loopback | 真实本机套接字，连接与业务消费者，实际 SQLite/CSV，对端捕获发送字节 | USB 驱动、串口电气连接、设备固件的真实执行结果 |
| Windows WPF 验收 | 控件绑定、线程调度、单图/多图、布局、切页、关闭窗口 | 未连接设备时的硬件行为；HTML 原型不能替代正式 WPF 验收 |
| 虚拟/实体串口验收 | `SerialPort` 链路、分包节奏、设备或对端收发、断线与重连 | 虚拟串口不能替代实体适配器和设备的电气/驱动/固件验证 |
| 长时间与故障验收 | 高负载、持续采集、磁盘/权限/连接故障、数据计数一致性 | 短时测试不能宣称所有通道数、波特率和采样率都可靠 |

## 运行自动测试

在 Windows + .NET 8 SDK 环境，从仓库根执行：

```powershell
dotnet restore MagnetometerSystem.sln
dotnet build MagnetometerSystem.sln -c Debug
dotnet test MagnetometerSystem.sln -c Debug --logger trx --results-directory artifacts/test-results
```

分层运行现有项目：

```powershell
dotnet test tests/MagnetometerSystem.Core.Tests/MagnetometerSystem.Core.Tests.csproj -c Debug
dotnet test tests/MagnetometerSystem.Infrastructure.Tests/MagnetometerSystem.Infrastructure.Tests.csproj -c Debug
dotnet test tests/MagnetometerSystem.App.Tests/MagnetometerSystem.App.Tests.csproj -c Debug
```

需要覆盖率时使用测试项目已有的 collector：

```powershell
dotnet test MagnetometerSystem.sln -c Debug --collect:"XPlat Code Coverage" --results-directory artifacts/coverage
```

测试数据库、导出文件、监听端口必须由测试独立创建并清理。使用 loopback 地址与动态端口，避免依赖特定外部设备、固定机器路径或用户正在使用的数据库。保存 TRX、覆盖率报告和失败日志；记录实际提交、配置和环境。

## 整体验收

v0.7.3 对应 [Issue #60 第 4 步](https://github.com/YIALU/MagnetometerSystem/issues/60)。下表给出可复现的检查点。运行结果按提交分别记录在 PR 及 Windows CI 的 `windows-test-results` 中。表中的 `I` 是 `tests/MagnetometerSystem.Infrastructure.Tests`，`A` 是 `tests/MagnetometerSystem.App.Tests`。文件名省略 `.cs`。缩写 `H` 指 I 下的 `HeadlessAcquisitionTests`，`W` 指 A 下的 `ShutdownUpdateTests`，点号后的部分是分文件名。

| 验收项 | 文件和测试方法 | 核对结果的依据 |
| --- | --- | --- |
| ① 引擎独立 | H.Recording 的 `DatabaseFailureDrainsFileOnceAndRetryLeavesItUntouched`，W.LiveDisplay 的 `DisplayChangesAndFragmentedAckAreIndependentOfRawWrites` | 无 WPF 跑完 TCP、记录、解析、SQLite、重试和停止。另用真实主窗口切页、折叠、暂停、切换 HEX、滤波、触发改正失败和发送命令。 |
| ② 顺序与计数 | H.Order 的 `OnlyWrittenBlocksReachFeedAndFlushIsIndependent`、`SqliteWriteLockSeparatesAcceptedFromCommittedWhileRecording` | 分别暂停原文追加与块索引写入，观察解析器实际入口。锁库期间接纳 3 条、已提交 1 条、待写 2 条。核对文件字节和数据库条数两组计数。 |
| ③ 逐字节比对 | H.Acceptance 的 `AsciiDeliveryPreservesEverySegmentAndTrailingPartial`，H.Recording 的 `SingleBytesRandomSplitsAndStickyFramesPreserveBinaryNoise` | 单字节、固定种子分包和一次多帧投送。逐段比对 ASCII、CRLF、二进制、00 FF、应答、坏校验和半帧。TCP 对端写入次数和接收端回调次数可以不同。 |
| ④ 原文独立于配置 | H.Recording 的 `RxIsIdenticalWithDifferentFrozenScales`，H.Acceptance 的 `ByteOrderAndChannelOrderChangeValuesButNeverWireBytes` | 同一行 14 B 得到 100、10、8，反复还原和错误分隔符拒收后逐字节比对。另用非对称二进制数验证端序、名称、单位和映射。 |
| ⑤ 错误协议可恢复 | H.Acceptance 的 `WrongLiveProtocolCanBeCorrectedWithoutChangingTheSession` | 由错误倍率或全拒收的实采目录重算，正确协议得到两行 100、2、3，缺列行可定位。核对原会话、目录和另存 CSV。 |
| ⑥ 首尾及重连 | W.Acceptance 的 `LastTcpByteInFlightReachesDiskBeforeWindowExitOrConcurrentStops`，H.Recording 的 `SlowParserDoesNotBlockFileOrJoinFramesAcrossTcpReconnect`，H.Acceptance 的 `CtmbsAcrossUtcMidnightUsesCapturedReceiptThroughCsv` | 接通即发、断线不拼帧、末字节回调未返回时停止或退出、再开会话不覆盖。跨日按接收 UTC 推算设备日期并核对 CSV。 |
| ⑦ 独立性 | W.LiveDisplay 的 `DisplayChangesAndFragmentedAckAreIndependentOfRawWrites`，I/OfflineRestoreTests.Replay 的 `SameFileNewMappingsAndAllRejectedNeverTouchSource` | 开关记录时核对 TX、分片 ACK、实时事件、数据库表结构及读数内容。写入阻塞时已交付的应答仍能识别。重解析不写源。 |
| ⑧ 故障与恢复 | I/RawRecordingFileTests 的 `PreflightRefusesAnExistingDirectoryWithoutCreatePermission`、`InterruptedWriteCanOnlyExportTheIndexedLine`、`TimedOutCheckpointCannotChangeTheClosedSessionWhenItFinallyReturns`，H.Backlog 的 `FullQueueBehindRealFileWriterPreservesExactlyTheDeliveredPrefix`，H.Recording 的 `DiskQuotaOnRxFramesAndSqliteIsRetriedWithoutDuplicates`，I/OfflineRestoreTests 的 `OnlyVerifiedPrefixIsRecoverable` | 预检拒绝、短写、容量耗尽、积压等待与超时、强杀、索引截断、迟到刷盘。连同①②核实未接纳范围、文件完整性与数据库重试。无索引尾部只看原文。 |
| ⑨ 多任务隔离 | H.Acceptance 的 `LiveCommitOverlapsHistoricalCorrectionPagingExportAndRestore`，W.History 的 `HistoryJobsCannotReplayIntoLiveDataAndPlaybackAfterStopOnlyDisplays`、`ReconnectAndUnsavedTailBothExcludePlayAndSeekUntilRetry` | 用分页、导出、离线重算信号和库中未发布的改正版本证明重叠。检查历史原值、两版改正、通道单位及实时新增量。重连和待重试时拦截播放与定位，结束后只送显示流。 |
| ⑩ 性能与设备 | H.Throughput 的 `PacedSimulatedThroughput`、`PacedTcpThroughput`，可选串口测试见下表 | 同一组递增帧，开关记录各跑 100 与 1,000 条/秒。按序核对全部接纳和提交值，开启时还核对每个字节。 |

用例共用 I/`RecordingAcceptance.cs` 按发送端样本核对段、块序、接收与刷盘计数、原始读数和 SQLite。I/`ConcurrentHistory.cs` 建立 6,001 条历史数据并核对三份 CSV。WPF 用例由 STA 测试宿主驱动，不能代替人工看图和现场操作。

| 项目 | 可控模拟 | 真实 TCP 回环 | 虚拟串口 | 实体串口与仪器 |
| --- | --- | --- | --- | --- |
| 输入 | 每次回调 1 B 或每块 10 帧 | 独立套接字，对端每次写一帧 | 互连端口，需指定收发端 | 单列物理适配器回灌和仪器自然输出 |
| 证据 | CI 的 `source=byte`、`source=batch` | CI 的 `source=tcp` 及以上断线测试 | 本版待验，`OptionalSerialLoopbackTests` 和 `OptionalSerialChainTests` | 本版待验，需驱动、线速、设备和独立参考记录 |

**性能读法**　每帧 14 B，预热 1 条，按目标节奏发送 5 秒。TRX 的 `RAW-BENCH` 给出预热后的实际回调数、字节/秒、接纳和提交条/秒（含停止耗时）、进程 CPU（100% 为一核）、工作集和托管内存、待写字节与条数采样峰值、原文及两种索引大小和收尾毫秒数。文件大小包含预热帧。关闭时待写报文字节记 0。采样可能错过瞬时峰值。固定机器长测交替开关、每种至少三次，报告中位和最慢值，检查是否持续积压。

**现场确认单**　沿用有版本、环境和输入记录的实机回执，缺项单独补验。

1. 按[串口与设备验收](#可选串口与设备验收)配置收发端。用物理适配器回灌同一输入，再用真实仪器检查首尾、持续小块、USB 拔插重开、获准查询的实际发送和应答。用独立抓取或设备计数对账。115200 8N1 理论上限约 11,520 B/s，14 B × 1,000 条/秒须提高线速或降低频率。
2. Windows 专用测试卷验证写满和释放空间后重试、拔盘或网络中断、最小化后单次提示音和通知。按使用环境核对 FAT32 单文件上限、OneDrive 桌面另存、跨日异机还原、安装更新卸载保留报文。强杀测试不能证明掉电后设备缓存已落盘。

## 当前证据与缺口

### v0.7.4 双探头联合校正

- `StorageFaultAcquisitionTests.PreviewExceptionStopsAndStillClosesTheAcceptedTail` 在有效帧后接入残帧，再让预览读取失败。9 字节输入应接纳、提交 1 条，剩余 3 字节未接纳。`PreviewFailurePreservesEveryCompleteFrameAndCountsTheLateTailOnce` 加入停收期间抵达的尾块，核对两条完整读数、显示和原始入库顺序。另用 `HeadlessAcquisitionTests` 检查重连、坏帧与重同步后帧首位置与原始报文索引一致。
- `BusyDatabaseMessageTests.CalibrationHistoryFailure_IsReportedWhileTheParametersAreSaved` 用 120 个合成样本拟合，单独拒绝历史表写入，核对参数仍可读取、故障提示和重试后的配置 ID、历史条数与矩阵。没有匹配样本批次的结果不得借用界面单位保存。
- `DualProbeCalculatorTests` 和 `PairedCalibrationCsvImporterTests` 用可重复的合成三分量校验偏置、正旋转、平移、共享参考场、退化输入和 nT/uT/mT/T 换算。重点核对单侧第 4 点异常时，双方内参只用同一批 47 点，原点号和复算值保留。手动 43 对、其他来源 100 对为拟合下限，矢量差恰为 40 nT 时不通过。
- `JointCorrectionTests`、`JointCorrectionPersistenceTests` 和 `HeadlessAcquisitionTests.JointDisplay_OnlyTransformsTheDisplayStreamAndPreservesFirstAndLastFrames` 检查重复改正、旧配置、联合配置缺项、映射和单位，利用本机 TCP 回环和临时 SQLite 核对首尾帧原始值。
- `CsvExporterTests.PairedCalibration_RoundTripOnlyUnambiguousRawExports` 通过临时 SQLite 实际导出三种数据源，分别核对带表头和无表头的回导。另验全空 TSV 行、数字时间和超大稀疏点号。外部断号只提示，固定手动姿态缺号和真实缺测行均不能全批通过。
- `LiveCalibrationCollectorTests.JointRetake_UsesOnlyFramesWhoseFirstByteArrivedAfterStart` 在本机 TCP 回环阻塞解析，分别使用接收队列与原始报文回读，验证旧十帧、跨界半帧、交织、调钟、取消与重连。核对最终两组三轴仅取十条新帧均值，原始表仍保存全部 40 帧。
- `CalibrationWizardTests` 延迟第一次写入，在等待时切换模式、重算及改变参数，核对两组参数、序列号、备注和历史归属。另验重入、首写失败与第二组写入失败。配置库测试修改临时库中的单条联合记录，检查坏项可见、不可应用或导出，旧窗口无法覆盖，健康配置可用。
- `CalibrationWizardTests.ReversedSession_SwitchingModesFitsAndReplaysByProbeNumber` 把 100 对同步原始值按 X2、X1、Y2、Y1、Z2、Z1 存入临时库。分别先选联合、先独立加载再切联合，核对两套偏置、旋转方向、保存、回放与切回独立后的顺序。另验未知或重名时手选、切换前在途读取失效和断开后不能跳过核对。
- `IndependentOrder_` 用例覆盖反序会话先联合再切独立和直接独立加载，保存 P 与 P_第二组后重读 SQLite。验证实时首帧、回放、批量和 CSV 回读结果。合成球面首行两路 Z 均为 47520 nT，100 行逐轴核对。另测正序、CCT-5、单探头、改列序、手工确认和旧配置冲突。映射不可靠时不得先写版本或文件。Windows 上还需看编辑框的默认值、手工覆盖及批量确认框所列序号。
- `HeadlessAcquisitionTests.Display_ZeroAcceptedFramesStillBindTheSessionLayout` 在第一会话没有有效帧时切换到第二会话。覆盖开机前或会话中设置独立、联合快照，同布局正常改正，换布局时保留原值并提示，更新映射后下一帧可用。
- `JointBatch_Changing` 切换联合配置或仅换内含的第二组，手填第一组后仍需确认第二组。检查确认前和确认期间切换都不会写入旧改正或 CSV。`JointManual_AfterIndependentCollection` 以交错六轴独立采满 48 点，切至联合重采，核对记录、取消、重算与来源改变。
- `ProfileRefresh_AllEntries` 在临时 SQLite 中更新同 ID 参数，检查实时下一帧、回放、批量结果和 CSV，并模拟换源时回写空选项。Windows 上另跑 `CorrectionProfileBindingTests`，以 STA 窗口内真实 ComboBox 检查三处双向绑定、第二组筛选、手填序号和删除后的选择。
- `JointCorrectionWorkflowTests` 从双三轴 ASCII 同布局重连，再切换 CCT-5 或原地修改通道。同步送入合成首帧，检查实时、回放、批量数值和顺序一致，原始入库值不变。连接中切换协议，核对旧会话不会使用新布局的快照。加载重名、缺轴、未知轴名的会话后，应要求重新填写映射。手工清空或选用其他独立参数后，检查已保存原始值和历史版本未变。
- 在 Windows 运行 `dotnet test MagnetometerSystem.sln -c Debug --filter "FullyQualifiedName~Joint|FullyQualifiedName~DualProbe|FullyQualifiedName~PairedCalibration|FullyQualifiedName~CalibrationWizard|FullyQualifiedName~CalibrationLibrary|FullyQualifiedName~FittingChannelMap|FullyQualifiedName~OrthogonalityFittingLayout|FullyQualifiedName~IndependentOrder_|FullyQualifiedName~ZeroAcceptedFrames"`，覆盖上述用例和 App 结果图表。再跑完整回归，复核单三轴及双三轴独立模式。
- Windows 人工检查时，手动 48 点选双探头联合模式，令一侧单点总场明显偏大。核对两列总场 σ、全点及有效点统计，切换总场、矢量差、三轴差曲线，定位异常点。有效点通过时若尚有排除点，应禁止保存。取消重采应保留原记录，完成重采应只替换所选姿态的两路数据并自动重算。全批通过后保存、重启、重载配置，核对两组通道顺序、参考场与对齐结果。
- 真实设备另验两探头同步、单位、轴向、姿态复现和磁场均匀性。对同一帧比对实时显示、历史回放和批量导出，禁用后核对原值。模拟输入及本机回环不能证明探头实际同步或测量精度。

### v0.7.2 离线还原与异常恢复

- `OfflineRestoreTests` 用真实 v1 写入器生成目录，分别破坏清单、索引头、行 CRC、范围、原文和尾部，校验三类范围、未正常结束状态、无索引查看、异协议重算以及操作前后所有源文件逐字节一致。覆盖分块、重连、时钟回拨、CTMBS 双向跨日、二进制坏校验和全拒收。
- `OfflineRestoreTests.Export.cs` 校验 UTF-8 CSV 的 UTC 七位小数、来源列、三轴和双三轴校正回读、取消、越界输出和源变化。独占测试生成超过 2 GiB 的原文，TRX 中 `OFFLINE-LARGE` 报告扫描耗时、采样的托管内存和进程工作集峰值。耗时从读取开始，不含样本生成。内存数字包含测试宿主，不能替代实机长时间观察。
- `HeadlessAcquisitionTests.Offline.cs` 让真实 TCP 回环与临时 SQLite 采集和独立重解析交错，比较现场发送字节、读数与显示事件、已提交数、原目录、原会话及还原 UTC。离线任务不调用实时回放。`ShutdownUpdateTests.Offline.cs` 检查删除原会话后仍可从目录还原、切换倍率和拦截错误关联。
- 回归用真实 TCP 分别在 CCT-5 收到 `FF 5A 00` 后停止和断线重连再收有效帧，核对新旧拒收映射、后续段和损坏拦截。另测无关链接及指回源目录的链接、Windows 短路径和托管运行器上的 SUBST、临时文件清理失败、ASCII 残留二进制段及复合分隔符。
- 人工验收另测跨电脑只读副本、OneDrive 同步桌面、移动盘拔出与网络盘失联、后台扫描和重扫、繁忙时取消、低分辨率及缩放。用相同目录在不同时区、日期核对 CTMBS 跨日。真实串口、断电和磁盘缓存行为需单独记录。

### v0.7.1 保存原始报文

- `HeadlessAcquisitionTests.Recording.cs` 以真实文件、临时 SQLite 与真实 TCP 对端核对 RX、段界、CRC32、时钟跳变、接受和拒收范围、零有效帧及 TX 隔离。阻塞普通订阅者时，后续段仍能先写完。SQLite 插入触发器制造事务失败，重试前后逐字节核对目录内容。
- `PacedTcpThroughput` 在 Windows 独占测试集合中运行 100 和 1000 条/秒、开关两种模式。每组预热 1 条，发送 5 秒，每条 14 字节。TRX 中的 `RAW-BENCH` 含实际吞吐、测试进程 CPU（单核 100%）、工作集和待写峰值采样、文件大小与停止耗时。TCP 可能合包，不能把每秒读数当成每秒回调数。
- `RawRecordingFileTests` 核对目录搬迁、同名段独占、检查点及索引长度。独立测试宿主在第二块原文刚写入时被终止，第一块的检查点和未完成清单必须保留。`ShutdownUpdateTests.Recording.cs` 通过真实 WPF 主窗口检查故障横幅、单次提醒、数据库重试提示、删除提示、预检期间退出和停止时写入失败。
- 限额写入器在真实原文和帧索引上制造短写，SQLite 自增号达到上限产生真实 SQLITE_FULL。验证两者同时失败、帧索引只写半行、读数提交成功但索引仍失败、重试及首错保留。Windows 使用真实文件锁验证清单替换、退出和索引补写。另测空间分级与恢复、CRC 不符、迁移后查找、超时隔离后立即开始新会话。用模拟余量判断阈值，未占满 CI 机器磁盘。待在 Windows 实机用专用测试卷核对真实写满、拔盘、FAT32 单文件限制、网络盘中断、后台通知及提示音。用独立临时目录核对安装、覆盖更新和卸载两种选择都保留报文与登记，详见[发布流程](发布流程.md)。人工强制结束进程后只保留现场，离线恢复见 v0.7.2 验收项。

### v0.7.0 采集引擎

- `HeadlessAcquisitionTests` 在无 WPF 环境下使用真实 TCP 回环与临时 SQLite，核对首尾帧、重连、接收时间、停收、重试和数据库内容。`AcquisitionBoundaryTests` 在应用调用链上使用同一组 ASCII 与二进制输入，对比迁移前后的条数、值和顺序。记录接口用内存替身覆盖正常、暂停和追加失败，另测关闭记录。故障检查原因、连接段、块号和位置，不涉及文件系统写入或恢复。
- `AcquisitionClockTests`、`Ctmbs3X2000ParserTests` 覆盖分包、同块多帧、延后重新同步、对时和跨午夜日期。`ReceiveQueueTests` 用小容量和短超时检查等待、唤醒、超限和排空。实际限制按每块字节数加 128 字节估算，合计 64 MiB，连续等满 10 秒才停止。
- `SerialReceiveLifecycleTests` 用可控读取回调复现并发和同线程重入，验证读取、交付与段结束的先后。`TcpAcquisitionLoopbackTests` 验证真实网络流。`StorageFaultAcquisitionTests`、`ShutdownUpdateTests` 和 `HeadlessAcquisitionTests` 还核对首次断开异常后的自动重试、积压提示、建会话失败、故障停收和重试时的事件顺序、队列排空后的未接纳字节数、正常停止时锁库、重连和停收时的残帧诊断（含 CR 分行与 CRLF 配对）、记录路径与诊断访问异常、运行日志。以上不覆盖真实串口驱动、设备吞吐、硬件缓冲和人工操作，仍须按后文验收。

用同一份输入核对迁移前后结果时，先看 [v0.6.42 对照测试](https://github.com/YIALU/MagnetometerSystem/actions/runs/52064027393) 的 TRX。旧版手动停止漏掉已读到的最后一字节，原始报文面板更新时下一次接收被阻塞，这两项在旧版失败。ASCII 和二进制输入各有 3 条有效读数，按自增 ID 的顺序应为 `[100,2,3]`、`[-7.5,8,9]`、`[0,11,12]`。用可控时钟让订阅者每次耗时 100 ms，旧版同块三帧与送达时刻相差 0、100、200 ms，[迁移后的 Windows 对照运行](https://github.com/YIALU/MagnetometerSystem/actions/runs/52065738903) 为 0、1、2 个 tick（每个 0.1 微秒），首尾帧、慢界面及上述数值和顺序检查均通过。

### 其他自动测试

- `Core.Tests`：ASCII/二进制/专用解析器、分包与错误帧、通道映射和顺序、命令帧/CRC、缓冲区、公式、统计、降采样、校正计算与读数模型。
- `Infrastructure.Tests`：临时 SQLite 的会话/读数读写与计数、配置保存、CSV 通道与时间筛选/空会话/取消，以及更新服务逻辑。
- `AcquisitionProtocolTests` / `TcpAcquisitionLoopbackTests`：协议边界、真实 TCP 分包解析、对端接收到的命令字节、并发发送完整帧、有限重连。
- `AcquisitionStorageWorkflowTests`：原始/显示数据隔离、存储提交与失败后重试、停止尾批、原始/校正导出，以及旧固定列数据保留。
- `App.Tests`：在共享 STA / WPF Dispatcher 环境运行实际 ViewModel。`ProtocolFlowTests` 通过真实 TCP → `AcquisitionEngine` → 临时 SQLite，并观察连接与会话页面的状态，覆盖 21 通道、温度单位、首帧/定时批次/停止尾批，以及 `DeviceCommandViewModel` 对端字节和分片响应。`HistoryPlaybackViewModelTests` 使用真实临时 SQLite，验证通道/单位、显式校正索引、原始值保护、时间戳倍速、完成后复播、实时连接互斥，并加载实际历史视图检查内嵌曲线绑定和温度轴。
- `RealtimeWorkspaceTests` / `WorkspaceLayoutTests`：实际 WPF 工作台、单图温度轴、原始值统计、通道重排、65 通道、折叠/专注状态恢复和控件绑定。`ShutdownUpdateTests` 验证更新与正常关闭前等待尾批和设置保存、取消更新、真实 SQLite 写入失败阻止安装及显式重试；安装器与这组测试的连接使用替身，不执行真实安装。
- `MultiPlatformUpdateServiceTests`：真实更新解析、下载与文件校验调用链，使用隔离 HttpMessageHandler 和临时目录验证双平台版本不同步、单平台失败、指定平台、同版本镜像切换、取消和坏校验；不是外网下载证据。`UpdateSourceUiTests` 使用真实临时 SQLite 和 WPF 控件验证平台偏好持久化、下载选择、两项目链接；真实安装升级仍需人工验收。
- `CtmbsAcquisitionFlowTests`：真实 TCP 夹入状态/参数响应、坏长度头和合法推送，仅合法测量入库与绘图。`VariableLengthSegmentParserTests` 覆盖保留区、未映射尾部、动态校验和帧尾；`ZdzUnitAxesTests` / `UnitWorkflowTests` 覆盖各单位轴范围、回放单位、计算单位及非法来源。
- 界面重设计后新增（见 [交接](ui-redesign/交接.md)）：`NativeWorkspace…` 打开真实主窗口，切换全部页面、校正页三个页签和向导四步并断言无绑定错误；`DisconnectKeepsLastCurveVisible…` 经真实 TCP 连接 → 收帧 → 断开，验证未启用校正时曲线也有数据、断开后空状态不遮住曲线；`RawFramesDockShowsPerFrameResults…` 经真实 TCP 发送噪声、正确帧和坏校验帧，验证“原始报文”逐帧记录（通过 / XOR 校验失败及两个值 / 重新同步丢弃字节）和“收发”行；`DraggingOnPlot…` 验证拖动选区间、区间统计使用原始值、十字准线读数；`CalibrationWizardTests` 用总线读数走完正交度向导采集 → 计算 → 保存 → 配置库，覆盖手动 48 点的记录 / 撤销 / 清空 / 链路条记录，并用一个确定性用例防止校正采集在接收锁内同步等待界面线程（该用例在旧写法下会超时）；`AnalysisViewModelTests` 用真实临时 SQLite 的 65 分钟会话验证分块边界去重、原始值优先、闭区间时间段、空段 / 非法段提示、CSV 转义与精度、按块取消；`DialogRenderTests` 逐个打开六个对话框并检查绑定。`ProtocolFlowTests` 的两个命令用例同时断言结构化收发记录。Core 的 `ParseRecordLogTests` 覆盖三类解析器的逐帧记录、合并与有界缓冲。
- `ReadingOrderTests` / `LargeSessionPagingTests` / `SavedSessionConsistencyTests`：真实临时 SQLite 中同一毫秒、不同时区偏移和新旧格式混合的读数，查询、分页、改正结果和 CSV 顺序一致；60 万条会话分页期间，另一个会话的保存有提交、没有失败，回读条数和内容一致；用时只写入测试输出，不能说明保存延迟不受影响；读取途中会话被另一实例删除时各入口中止；会话仍在增长时改正与导出用同一批读数，三种结果分别提示。
- `UnreadableTimestampTests`：时间文本无法识别时，查询、分页和导出都失败并指出会话和读数编号，恢复会话跳过它并记日志；续读位置和导出的读数不能用于别的会话；条数上限和取消。
- `LargeSessionCancelTests`：大会话（早期版本两种偏移、当前格式有无接收记录）读取首页期间取消和点数上限及时生效，首页用时和取消用时写入测试输出。日常用 60 万条，设置 `MAGNETOMETER_TEST_PERF=1` 时用 600 万条。
- `ChartSourceSwitchTests`：换数据源后首帧前不显示上一次的最新值和统计；`ChartIdleRefreshTests` 用真实多图控件验证曲线和十字准线同时清掉、停止采集后保留；`LiveChainContinuityTests` 验证自动重连时保留。
- `SimulatorScriptTests`：运行 `tools/serial_simulator` 的 Python 测试（替身串口），核对正常结束和各种串口异常的退出码；没有 Python 时跳过。
- `AnalysisPerformanceTests`：只在设置 `MAGNETOMETER_TEST_PERF=1` 时运行，生成约百万条读数的临时库并记录分析耗时与内存（结果见下方记录），默认跳过。

这些条目表示测试代码的覆盖范围。下方日期记录仅对应当时版本，本次记录见对应提交的 CI 和 PR；实体串口、真实设备 ACK/执行结果与长时间稳定性，在没有对应运行记录时一律视为未验证。

历史 `archive/18-TASK-TESTS-单元测试与集成测试.md` 中的“零测试”“目标覆盖率 ≥ 80%”是早期规划，不能用作当前测试结论。

## 2026-10-04 首轮验证记录

环境为 Windows 本机、当前工作区修改、Debug 构建；Core/Infrastructure 目标为 `net8.0`，App 为 `net8.0-windows`。完成构建后，最终串行执行：

```powershell
dotnet test MagnetometerSystem.sln --no-build --no-restore -m:1 --verbosity minimal --logger trx --results-directory .codex_tmp/TestResults-final
```

| 项目 | 通过 | 跳过 | 失败 | 最终 TRX |
| --- | ---: | ---: | ---: | --- |
| Core | 297 | 1 | 0 | `03_54_59.trx`（首轮本机记录） |
| Infrastructure | 65 | 0 | 0 | `03_55_00.trx`（首轮本机记录） |
| App | 20 | 0 | 0 | `03_55_11.trx`（首轮本机记录） |
| 合计 | **382** | **1** | **0** | 三个项目均已发现并执行 |

唯一跳过项是 `OptionalSerialLoopbackTests.ConnectedSerialPair_ReceivesDataAndWritesExactCommandBytes`，原因是未配置互连串口环境；这不代表串口验收通过。此前一次运行中 Infrastructure 测试发现器临时未加载依赖，该次漏发现没有计入通过结果；其后独立运行 65 项通过，并由上述最终串行全套运行再次确认。

已加载并检查实际 WPF 主窗口，保存了专注曲线截图 `workspace-focus.png` 和辅助面板展开截图 `workspace-expanded.png`，并完成目视核验。TRX 与截图是本机 `.codex_tmp` 下的验证产物，不作为源码提交，也不会随新克隆自动出现。

构建保留已有 `NU1701` 警告：`SkiaSharp.Views.WPF 3.119.0` 使用 .NET Framework 兼容资源还原；本次 WPF 测试通过不消除此依赖兼容性警告。本轮没有执行虚拟/实体串口验收、真实安装器升级、设备执行确认或长时间吞吐测试，也未给出代码覆盖率百分比。TCP 对端模拟响应证明响应处理路径，不能替代真实设备证据。

## 2026-10-04 PR 审查修复与 V0.5.0 验证

在独立 worktree、Windows / SDK 9.0.312（目标 .NET 8）中完成构建与串行回归。构建禁用编译服务器并串行执行；WPF DLL 临时被 360 进程占用时，等待后重试构建成功再运行测试，未使用失败构建作为通过证据。

```powershell
dotnet build MagnetometerSystem.sln -c Debug --no-restore --disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false -p:BuildInParallel=false
dotnet test MagnetometerSystem.sln -c Debug --no-build --no-restore -m:1 --verbosity minimal --logger trx --results-directory .codex_tmp/TestResults-v050-commands
```

| 项目 | 通过 | 跳过 | 失败 | TRX 时间 |
| --- | ---: | ---: | ---: | --- |
| Core | 414 | 1 | 0 | 22_19_45 |
| Infrastructure | 113 | 0 | 0 | 22_19_46 |
| App | 89 | 0 | 0 | 22_19_53 |
| 合计 | **616** | **1** | **0** | 2026-10-04，本机 `.codex_tmp/TestResults-v050-commands` |

曲线空闲重绘的回归在 `ChartIdleRefreshTests`：屏幕外窗口中的真实曲线视图加真实刷新定时器，统计取数、出帧和 ScottPlot 绘制次数。覆盖连接后停发与从未收到数据、折叠 / 最小化 / 换页时不画而读数和统计继续更新、恢复时立即显示最新、后台线程来数的刷新率与最后一条读数，以及空闲、暂停、断开三种状态下的各项显示操作；历史定位与播放在 `HistoryPlaybackViewModelTests`。CI 上的次数和耗时只用于对比修改前后，实机 CPU 占用需另行测量。

高速来数时界面线程的回归在 `HighRateUiTests`：真实工作区视图与真实 `DeviceCommandViewModel`，按次数断言而不是耗时。覆盖收发日志每次刷新只通知一次、只滚动一次且停在最新一条；暂停滚动时用户正在看的行不跳、可见行保持同一个行控件（悬停提示不被打断）；日志看不见（折叠、换页、最小化）时不通知不滚动，回到可见时一次补齐、顺序正确；原始报文与解析记录每批只滚动一次；接收状态每秒最多刷新 10 次并停在最后一帧（真实 TCP）；统计表原地更新、不重建行、没有绑定错误。`ChartIdleRefreshTests` 另有曲线不可见时读数和统计每秒最多刷新 5 次。本机实测的界面线程占用和帧率记录在 v0.6.30 的 PR 中；帧率受本机硬件渲染上限影响，不代表其他电脑。

命令生命周期补充 4 项真实 TCP 回归：前条命令响应或超时前，后条不能进入连接写出；相同 ACK 的两条命令各自等待完整响应，实际超时释放排队，断连或释放取消在途等待并拒绝旧排队写出，重新连接后可再发送。对端实际接收字节及同步发送计数提供顺序证据；未配置响应判据的自由发送等待至超时或取消。协议没有请求 ID 时，超时或写出中断后 30 秒内，后面命令收到的匹配应答（只要有一个字节在此期间收到）一律标为“不能确定属于哪一条”，不算作后一条命令的确认（`CommandAttemptTests`，模拟连接）；更晚到达的仍无法识别，不能声称设备执行成功。

发布前图表性能回归补充 7 例：活动刷新只从环形缓冲区复制显示与统计窗口的并集，保留总点数；暂停时一次性冻结完整历史，支持扩窗。测试覆盖显示/统计独立窗口、零窗口语义、隐藏来源计算、100,000 点环绕及暂停后继续来数。65 通道在相同短窗口下比较 1,000 与 100,000 点历史的实际刷新分配量，验证不会因全部保留历史增长而每帧复制全量；分配测试没有连接绘图控件，不代表完整绘制耗时或设备长时间吞吐已通过。

串口回调补充 3 例：生产接收边界在 I/O 锁内读取、锁外通知；受控阻塞订阅者时，并发断开或释放可先取得锁并完成。测试还验证读取异常通知及抛错订阅者隔离，后续有效字节仍可分发。这些测试未打开端口，只验证托管锁边界；不能替代实际 SerialPort 驱动关闭、尾包和硬件验收。

CTMBS 简单响应再补充 3 例：11 种未知或损坏响应遍历全部分割位置，错误只计一次且后续测量仍可解析；四种完整合法 token 逐字节输入不报错。登录 ACK 后的仪器 ID、clock 和标准带长度响应保留原规则。

通道身份补充 7 项 Core 回归：按协议通道码映射 D/H/Z/T，交换和逆序逐字节输入仍得到相同通道值；未知或重复码拒绝一次后恢复，合法多组历史响应仍不生成实时读数。拟合保护补充 7 项 WPF/真实 SQLite 回归：只接受完整同单位三轴/双三轴数据源，拒绝额外、混合或不一致布局；标准连续/手动采集保持可用，运行中布局变化只停止拟合，历史导入拒绝时保留原数据集和原始库。任意拟合通道选择尚未实现，该保护不代表支持任意协议布局直接拟合；需先整理为明确三轴 CSV。

新增证据包括：默认采集/改正失败时真实 TCP 同时到达 SQLite 与图表；CTMBS 状态响应不入测量库、坏长头即时恢复；变长载荷的动态校验与帧尾；单位迁移、回放与异单位轴范围；真实 SQLite 写入失败后的安装阻止、恢复重试、正常关闭尾帧。`InstallerHandoffTests` 的三个真实进程测试验证应用及互斥锁退出后才启动替身安装器、超时不启动、失效进程不能完成交接。

复审补充覆盖：CTMBS 无数据 ERR 不结束命令等待，损坏简单响应后重新同步，UTC 午夜/跨年日期选择；CSV 在导出中、末尾及空会话确定性取消并清理临时文件。`StorageFaultAcquisitionTests` 使用真实 SQLite 故障，验证 UI 阻塞/断连延迟时停止接收、同包故障后的剩余帧拒收、定时尾批屏障、旧任务不影响新会话，以及重试成功后恰一次停止通知和单击重连。

数据库被其他程序长时间占用的回归在 `LongDatabaseLockTests`：另一个连接真实占住 SQLite 写锁，上限由测试注入，不等满 60 秒。覆盖占用 8 秒后按写入先后核对序号、时间与内存两种上限、停止那一刻提交的尾批、等待期间停止与重试、短写入轮流，以及非占用错误立即停止；`StorageFaultAcquisitionTests` 与 `ShutdownUpdateTests` 覆盖完整采集链路、界面状态和关闭程序。`ServiceRegistrationTests` 用产品的服务注册检查可选构造参数都有实现，并模拟重启核对图表顺序。`BusyDatabaseMessageTests` 覆盖占用时改设置、改名、改备注的说明和退出时补存，以及校准历史保存失败的提示。真实杀毒或备份软件的占用没有验证。

保存接纳再补充 5 项回归：第二帧已经解析、第一批恰在后台 SQLite 失败时，第二帧被拒绝且不增加接收计数或进入显示流；首条已接纳数据保留、重试恰好保存一次，之后可重新连接。四项 Core 用例验证故障关闭接纳、关键消费者拒绝或抛错不发布普通事件，以及准备期间发生故障不能重新开放接收。已接纳后才发生故障的读数仍保留计数、显示和待写责任；接纳不是事务提交。

另有两项三 ViewModel/SQLite 回归，在实时会话异步准备的确定位置结束或手动停止历史回放，确认只结束历史显示，不取消实时连接或清空其单位，立即到达的首帧完整入库且历史会话不变。

进一步覆盖匹配但巨大的 CTMBS 长度头后立即恢复、`dat+0` 收到完整有效实时帧后不再误报超时，以及两个 ZDZ 预设的设备存储下载被拒发（以随后普通命令的 TCP 字节顺序证明未写出下载前缀）。设备内部历史下载未实现隔离流程，不属于已支持功能。区间导出的名称和单位与数值在同一数据锁内复制，后台写出不再读取当前会话单位。

回放计时新增 6 项真实 SQLite/WPF 回归：标称 1000 Hz 与不均匀 0/4/10 秒记录、不同倍速、暂停续播、定位、动态及非法速度，以及 3000001 ticks 的精确末帧完成。会话标称采样率不用于重写记录时间轴。

CTMBS 通用重复长度封装中的合法状态/参数响应及多组 dat+5 响应不发布实时测量，也不计解析失败；损坏封装及可识别测量结构中的无效字段继续报错。单组 dat+5 若与实时帧完全相同且无请求标识，解析器无法区分来源，不能宣称实现批量请求隔离。新增播放/暂停转实时的完整三 ViewModel 回归，验证连接返回前的首帧进入新 SQLite 会话，历史数据不混入。

`pmr+clock` 使用文档明确规定的不重复长度格式 `$14\nYYYYMMDDHHMMSS\nack\n`，有效时间响应仅被消费，不产测量或报错；其他封装仍校验重复长度与帧尾。测试覆盖分割位置、逐字节输入、合法时间边界、无效时间/帧尾和损坏响应后的同步。真实 TCP 用逐片接收屏障验证时钟响应不增加计数或进入显示流，前后仅两条实际测量入库。

改正版本新增真实 SQLite/CSV 验证：两组配置、通道重排、同 ID 的偏移/矩阵修改分别形成独立版本；同版本重试不重复，旧 ID 可读，原始导出不变，CSV 写入完整版本标识。计算前冻结参数，异步操作不受随后编辑影响。5 项 WPF 回归覆盖会话切换后的过期成功/失败、清除选择、并发刷新和旧 ID；下拉只查版本 ID，不加载整组改正数据。

正交度单位新增 28 项回归：nT 参数拒绝 uT/mT/T 数据，µT/μT/uT 别名兼容；真实 TCP → ViewModel → SQLite 验证拒绝改正时仍保存和显示原始数据；历史回放及批量映射同样校验两组参数。真实 SQLite 旧表迁移和 JSON 保持缺单位参数为未知，不能自动标为 nT。50 uT 球样本执行实际拟合；WPF 验证输入单位冻结、参数保存、在途换数据后丢弃过期结果和清空旧参考场强，各单位下相同物理残差得到一致质量评级。

更新验证新增 20 项 HTTP handler/临时文件测试：有效 SHA256 是缓存复用及新包改名的必要条件，缺清单/条目、坏哈希、HTTP 失败和取消均不接受包。另有 9 项发布附件选择测试，验证精确版本与 win-x64 文件名，避免误选旧包、其他产品或架构。没有访问真实更新服务或运行安装器。

串口仍是环境跳过；未运行真实安装器、实体设备或长时间吞吐验收。便携 ZIP 另用 `build.ps1` 的实际 `Compress-Archive` 命令进行临时目录归档，检查可执行文件与 `portable.marker` 位于 ZIP 根目录并保留子目录；该检查不是一次正式发布。

## 2026-10-07 验证记录（界面重设计，v0.5.3）

环境为 Windows 本机，分支 `codex/ui-redesign`（基于 `master` v0.5.2，版本号升至 0.5.3，经 GitHub PR 审查），Debug 构建。`dotnet build MagnetometerSystem.sln -c Debug --no-restore` 0 错误（只有原有 `NU1701`），`dotnet test MagnetometerSystem.sln -c Debug --no-build --no-restore -m:1`：

| 项目 | 通过 | 跳过 | 失败 |
| --- | ---: | ---: | ---: |
| Core | 441 | 1 | 0 |
| Infrastructure | 136 | 0 | 0 |
| Feedback.Server | 11 | 0 | 0 |
| App | 134 | 2 | 0 |
| 合计 | **722** | **3** | **0** |

跳过项：两个串口测试（未设端口变量）与 `AnalysisPerformanceTests`。`WpfTestHost` 现在打开 WPF 绑定跟踪（未附加调试器时默认关闭），各测试“无绑定错误”的断言此前实际上收不到任何输出；打开后全部通过。

虚拟串口：本机 ELTIMA Virtual Serial Port 的 COM1 ↔ COM2，115200 8N1。设 `MAGNETOMETER_TEST_RX_PORT=COM2`、`MAGNETOMETER_TEST_TX_PORT=COM1` 后，`OptionalSerialLoopbackTests` 与 `OptionalSerialChainTests` 均通过（后者见上文“可选串口与设备验收”）；链路条、原始报文与数据页截图经目视检查。这是虚拟串口业务链路，**不是实体适配器或真实数采卡验证**；数采卡的 CRC 参数仍待固件确认，内置预设因此仍默认禁止采集。没有手动运行程序逐项操作。

## 2026-10-07 验证记录（界面重设计续做，旧基线）

环境为 Windows 本机、当前工作区修改（未提交）、Debug 构建。运行 `dotnet build MagnetometerSystem.sln -c Debug`（0 错误，只有原有 `NU1701` 警告）后执行 `dotnet test MagnetometerSystem.sln -c Debug --no-build`：

| 项目 | 通过 | 跳过 | 失败 |
| --- | ---: | ---: | ---: |
| Core | 314 | 1 | 0 |
| Infrastructure | 65 | 0 | 0 |
| App | 33 | 1 | 0 |
| 合计 | **412** | **2** | **0** |

跳过项：`OptionalSerialLoopbackTests`（未配置互连串口）与 `AnalysisPerformanceTests`（可选性能实测，需 `MAGNETOMETER_TEST_PERF=1`；单独运行一次通过，数值见[需求池 REQ-005](需求池.md)）。本轮没有保存 TRX；界面截图来自 `MAGNETOMETER_TEST_SCREENSHOTS` 输出并经目视检查，没有手动运行程序逐项操作，没有串口或真实设备验证。

## 核心业务验收矩阵

| 场景 | 操作与断言 | 首选验证层 |
| --- | --- | --- |
| 自由协议与通道 | 不选择设备类型；检查不同通道数协议的名称、单位、索引、数量；验证 65 通道不会被旧 64 通道上限截断；采样率仅要求合法数值 | Core + 业务链路 + UI |
| 连接后立即收包 | 对端一建立连接就发首帧；会话先准备好，首帧存在数据库 | 业务链路 |
| ASCII 分包/粘包 | 按任意字节边界拆一行，一次发多行，跨读缓冲区发送；单次或积压数据超过单行上限时完整的行不丢，超长行只计一次异常；解析顺序和值一致 | Core + TCP/串口 |
| 二进制同步 | 噪声、截断帧、坏校验、正确帧连续发送；错误可诊断，后续帧可恢复 | Core + TCP/串口 |
| 帧定义与通道重排 | 修改帧段顺序、通道索引、缩放和字节序；数据库列名与值、曲线标题一致 | Core + 业务链路 |
| 正常自动保存 | 发送已知 N 条有效记录；停止并刷盘后数据库记录数、会话总数与期望相同 | 业务链路 + SQLite |
| 删除会话 | 另一实例正在采集、锁由真实外部进程持有、无法确认时均不能删除；异常退出的会话先恢复再删除；确认条数等于实存行数，条数变化时不删除；大会话分批删除期间另一实例实时保存不停收；中途失败后会话标为“删除未完成”且不可读取，重新打开后能继续删完；删除期间显示进度、禁用该会话的操作，关闭窗口不等待删除；选中删除未完成的会话时，除删除外的操作都不可用并说明原因，列表过期时命令在打开对话框前拒绝 | SQLite + 业务链路 |
| 批量改正与实时保存 | 批量保存期间持续实时写入、先批量后采集、跨实例写入均不停收；故障重试、尾批按序号检查；生成中断后旧版本完整、新版本不可见、重试不重不漏 | SQLite + 业务链路 |
| 停止尾批 | 未达到批量阈值时立即停止；最后一批不丢失、不重复 | 业务链路 |
| 断开/重连 | 自动重连保留当前会话；手动断开再连接创建新会话；远端断开、串口拔出后数据归属正确，停止时尾批完成 | TCP + 实体串口 + UI |
| 保存失败 | 模拟写入异常/数据库锁；首错立即停收、保留已接受批次，UI阻塞不延误门控，重试恢复无重复且不影响新会话 | 故障集成测试 + UI |
| 默认不校正 | 不选校正配置，保存与绘图完整可用 | 业务链路 + UI |
| 校正保护原始值 | 用已知非单位矩阵产生不同结果，验证校正前数值仍可查询并导出；额外通道如温度不被三轴算法改变 | Core + SQLite + CSV |
| 显示处理与保存隔离 | 暂停显示、滤波、显示偏移、清图、降采样、折叠和切页，数据库仍按原始数值记录 | 业务链路 + UI |
| 单图/多图 | 选中磁场与温度；单图只有一个绘图区且温度右轴，多图按通道绘制 | Windows WPF |
| 折叠/专注 | 右侧任务面板与底部停靠区独立开合，停靠区高度可拖动；专注模式增大曲线，退出恢复开合及输入，链路条的连接/保存状态仍可见 | Windows WPF |
| 分析功能 | 滚动统计/区间、计算通道、单位与索引、图形选择和导出保持一致；换数据源、缓冲回绕和暂停后区间统计与导出同源；历史分析留空端不限，读取离开界面线程且可按页取消 | Core + UI |
| 历史回放 | 加载指定会话、暂停/定位/倍速/切页；通道与单位从会话恢复，温度轴正确；实时连接存在或尾批未保存完成（慢写、失败待重试）时禁止回放，回放仅发布显示流；夏令时开始/结束与无回拨时区下顺序和经过时间正确 | 业务链路 + UI |
| CSV 一致性 | 与数据库逐条对账；验证通道顺序、时间筛选、逗号/引号名称、小数精度和不同系统区域设置 | SQLite + CSV |
| 命令真实写出 | 通过业务发送入口发送参数化 ASCII/HEX/二进制命令，由 TCP 服务端或串口另一端捕获；逐字节比较行尾、长度、字节序、校验 | TCP + 串口 |
| 命令响应 | 覆盖无响应、延迟、拒绝、无关帧、匹配 ACK；只有协议明确成功时才称执行成功 | 协议集成 + 设备 |
| 退出应用 | 收包期间关闭窗口，确认连接释放、尾批完成，重新打开可看到最后记录 | Windows WPF + SQLite |
| 旧库保护 | 识别旧固定列表并保留 legacy 表、会话计数和迁移提示；未转换数据不得显示为空库成功 | SQLite |

矩阵是验收要求。某行存在单元测试，并不意味着该行所有层次都已覆盖；报告必须给出实际执行层次。

### 界面验收（2026-10 重设计后）

以下需要在 Windows 上 `dotnet run` 后手动操作，自动测试只覆盖其中的绑定和 ViewModel 逻辑。记录时写明结果、日期和环境；没有记录的视为未验证。

| 场景 | 操作与断言 | 状态 |
| --- | --- | --- |
| 链路条计数 | 串口真实设备连接后，接收 / 解析 / 保存三段各自增长，实测频率与设备输出一致；断开后事件出现“会话已结束，尾批已提交”，数据页条数一致 | 未执行 |
| TCP 断线重连 | 重连期间链路条显示“连接中断”，数据页回放按钮禁用并说明原因；重连后计数继续 | 未执行 |
| 保存失败横幅 | 用其他程序独占锁住数据库：出现红色横幅、待写条数不清零；“重试写入”恢复后横幅消失，事件记“保存已恢复”，无重复或丢失 | 未执行 |
| 显示操作不影响保存 | 暂停、折叠侧栏 / 停靠区、专注、切页、显示偏移、滤波前后，保存条数与设备发送数一致 | 未执行 |
| 断开后曲线保留 | 停止采集后曲线仍在，空状态只在清空曲线或从未采集时出现 | 业务链路通过（TCP），UI 未手动检查 |
| 原始报文逐帧记录 | 改坏设备一帧的校验字节（或用 TCP 工具发送），看到“✗ 校验失败：计算 xx，帧内 yy，已重新同步”和随后的“⚠ 丢弃 N 字节” | 业务链路通过（TCP），未用真实设备 |
| 解析测试 | 粘贴真实设备的一段 HEX 输出，结果与实时解析一致；“解析过程”列出拒绝原因 | 未执行 |
| 曲线拖动选区间 / 十字准线 | 左键拖动后右侧“区间”页显示统计；悬停时读数为原始值；滚轮仍缩放时间窗口 | ViewModel 通过，鼠标操作未手动检查 |
| 收发记录 | 发送有应答的命令：发送行“已写出 N 字节”，应答行“应答匹配，x ms”；无应答时出现超时说明 | 业务链路通过（TCP 对端模拟），未用真实设备 |
| 正交度手动 48 点 | 在任意页面用链路条“记录当前点”，向导里的格子与计数同步；跳过、换顺序、重录、撤销 / 清空后格子与样本对应，原始 CSV 追加注释行 | ViewModel 通过，未用真实设备 |
| 手动 48 点实时指导 | 用方块、圆柱、梯度杆各一种真实探头，由未参与开发的人照提示完成一遍；核对转向、到位、停稳提示和左右手系设定，据此确定阈值 | 模拟读数与界面渲染检查；未用真实探头，未人工操作界面 |
| 正交度原始数据文件 | 开始采集后第 2 步显示文件名、目录和已写入行数，“打开文件”“打开所在文件夹”分别用默认程序打开 CSV、在资源管理器中选中该文件；同名文件不被覆盖；创建或写入失败时显示原因且采集继续 | ViewModel 通过（临时目录），测试截图检查；两个打开按钮未手动点击，未用真实设备 |
| 数据页导出 | 只勾部分通道，CSV 列名、单位、精度正确；旧格式会话显示“需迁移”且不能回放 / 导出 | 未执行 |
| 分析页 | 已知漂移的长会话，漂移速率与预期一致；取消可用；导出 CSV 首行带时间段与设置 | ViewModel 通过（临时 SQLite），UI 未手动检查 |
| 最小窗口 | 1100×680 下各页没有被截断或重叠的控件（含对话框） | 测试截图检查，未手动检查 |

写库失败后保留的是进程内批次，可在修复后重试；未提交队列不保证断电或强杀恢复。对这类故障需要持久化恢复日志的场景，必须另行设计并验证，不能根据正常停止测试推断已有保证。

图表每通道只保留最近 100,000 点，区间分析以当前保留数据为范围；完整会话查询与导出以 SQLite 为准。65 通道回归验证了取消旧显示截断，不构成任意通道数、速率和持续时间的性能保证；大规模吞吐仍需设备实测。

## TCP loopback 业务测试应怎样写

1. 在 `127.0.0.1` 的动态端口启动模拟设备端，使用真实 `TcpDeviceConnection`。
2. 通过应用实际使用的连接/会话入口运行采集。存储消费者应使用真实临时 SQLite；不要直接往数据库塞期望结果后声称验证了接收链路。
3. 在连接建立后立即发送确定性数据；分别制造分包、粘包、无效帧和正常结束。
4. 等待真实业务完成信号并停止采集，查询记录数、会话信息和具体通道值，再从数据库导出 CSV 对账。
5. 命令测试由对端读取实际到达的字节；只断言 `CommandFrameBuilder` 的返回数组，属于帧构造单元测试。
6. 可选校正使用已知参数，明确比对原始值与派生值；默认关闭路径也必须通过。

尽量用事件、完成任务和有界超时等待；不要靠任意固定延时掩盖竞态。涉及 WPF ViewModel 的测试需正确的 STA/Dispatcher 环境。不能因为测试使用了假 UI 调度器，就声称验证了真实窗口行为。

## 可选串口与设备验收

准备虚拟串口对（例如 COM11 ↔ COM12），或者两只实际串口适配器按电气标准连接。上位机使用一端，独立发送/监听程序使用另一端。测试前记录端口、波特率、数据位、停止位、校验、适配器/驱动及设备固件版本。

`OptionalSerialLoopbackTests` 使用两个互连端口；未设置端口环境变量时明确跳过，不算串口通过。在已准备好的测试端口上运行：

```powershell
$env:MAGNETOMETER_TEST_RX_PORT = 'COM11'
$env:MAGNETOMETER_TEST_TX_PORT = 'COM12'
$env:MAGNETOMETER_TEST_BAUD_RATE = '115200'
dotnet test tests/MagnetometerSystem.Core.Tests/MagnetometerSystem.Core.Tests.csproj -c Debug --filter FullyQualifiedName~OptionalSerialLoopbackTests
```

端口变量只指向本轮验收用的互连端口，不应指向正在进行正式采集的设备。该测试验证 `SerialPort` 传输；App + SQLite + 导出的完整串口流程还需按下列步骤核对。

同样的两个变量也启用 App 层的 `OptionalSerialChainTests`（RX 为上位机端，TX 为模拟设备端）：先确认内置“磁梯度数采卡-pt (仅磁场6通道)”的校验段默认不启用（固件未计算 CRC），可以直接连接；再勾选“启用校验”（预置 CRC-16/MODBUS，从“信息ID”段算起，低字节在前——这是测试假设，不是已确认的固件参数），从 TX 口随机切块发送 400 个有效 101 字节帧并混入噪声、半帧和坏 CRC 帧，经真实 `ConnectionViewModel` 断言解析数、接收字节数、逐帧解析记录、图表最新值、断开后 SQLite 中每个原始值与通道名/单位，以及数据页显示的条数：

```powershell
dotnet test tests/MagnetometerSystem.App.Tests/MagnetometerSystem.App.Tests.csproj -c Debug --filter FullyQualifiedName~OptionalSerialChainTests
```

手动联调推荐用 `tools/serial_simulator/` 的窗口程序（Python + `pyserial`）。它按上位机协议配置生成帧，配置可以来自内置预设、上位机已保存的协议或导出的 JSON；帧率、波形和噪声可调，能注入噪声字节、坏校验、截断帧，以及粘包和分包写入，并显示上位机发来的命令字节。用法见该目录的 README。它同样只是人工联调工具。

旧脚本 `magnetometer_test.py` 也能发送示例流；需要 Python 和 `pyserial`：

```powershell
python -m pip install pyserial
python magnetometer_test.py --port COM12 --baud 115200 --rate 100 --sensor triaxial --protocol ascii --count 1000
```

上位机连接 COM11，使用三个数值字段、逗号分隔、CRLF 行尾。脚本的 `--sensor` 只是旧版示例波形选择器，不是上位机设备类型限制。该脚本仅是人工联调工具，不自动证明入库、导出或命令响应正确。

验收至少包括：

1. 连续发送已知数量与序号的数据，结束后将发送记录、数据库、CSV 三方对账。
2. 发送端改变写入块大小与节奏，混入坏帧，确认接收恢复、错误可见。
3. 在低速和较高通道/速率组合下运行；记录持续时间、有效记录数、失败/丢弃数、CPU/内存、待写入峰值。不要用标称速率替代实测吞吐。
4. 上位机发送命令，对端记录精确字节并回送 ACK/拒绝/无关响应；设备执行结果由读取设备状态或实际行为确认。
5. 采集中拔出实体适配器、恢复连接，检查错误提示、会话边界和尾批；测试前使用可丢弃的验收数据。

虚拟串口无需每次日常单元测试运行，但发布前应按实际使用场景执行。没有串口环境时记录“未执行”，不能将跳过视为通过。

## 运行记录模板

```text
版本/提交：
日期、Windows/.NET/驱动版本：
执行命令与配置：
通过 / 失败 / 跳过：
链路：单元 / SQLite / TCP loopback / 虚拟串口 / 实体设备 / WPF
协议、通道数、标称与实测速率、持续时间：
发送数 / 解析数 / 已落库数 / 导出数 / 错误数：
命令：对端字节是否一致、ACK 证据、设备执行证据：
TRX/日志/截图/数据对账文件：
未覆盖范围与后续验收项：
```

## 2026-10-05 双平台更新开发验证

在基于 `459f881` 的独立 `codex/dual-platform-updates` 工作区，Windows、本机 Debug 构建后执行：

```powershell
dotnet test MagnetometerSystem.sln -c Debug --no-restore -m:1 --logger trx --results-directory .codex_tmp/test-results/final-dual-platform
```

| 项目 | 通过 | 跳过 | 失败 | 本机 TRX 时间 |
| --- | ---: | ---: | ---: | --- |
| Core | 414 | 1 | 0 | 01_02_25 |
| Infrastructure | 134 | 0 | 0 | 01_02_27 |
| App | 92 | 0 | 0 | 01_02_36 |
| 合计 | **640** | **1** | **0** | 本机 `.codex_tmp/test-results/final-dual-platform` |

新增 21 项更新服务与 3 项 WPF 回归：自动比较版本、指定平台、同版本附件完整性、两边不同步不降级、部分/全部接口失败诊断、草稿/预发布过滤、GitHub 发布时间、网络下载失败/中途断流的同版本镜像切换、重新校验镜像自身清单、坏校验拒绝、取消不切换；WPF 与真实 SQLite 验证平台偏好重启保持、退出时全局设置写回不覆盖、更新窗口选源与下载中禁选、两项目链接。其余更新安装交接与采集保存回归仍通过。

使用修改后的更新器匿名访问真实发布：Gitee 正常识别 V0.5.0；GitHub 返回 HTTP 403 `rate limit exceeded`，自动模式仍从 Gitee 获取更新并保留 GitHub 诊断，指定 GitHub 模式如实报告失败。这不是 GitHub 匿名查询成功的证据。两平台正常响应与镜像切换由隔离 Handler 的完整解析/下载/校验调用链验证；本次未重新做两平台全量发布包外网下载。

渲染并目视检查了关于、平台设置及更新选择窗口；截图为本机 `.codex_tmp/update-ui` 中的 `about-project-links.png`、`settings-update-sources.png`、`update-github.png`。上述 TRX、截图与临时联网探针不提交源码。构建保留原有 NU1701 警告；没有串口环境、没有执行真实安装升级。此为开发分支验证，未修改或重新发布既有 V0.5.0 发布包。

## 2026-10-05 匿名反馈实现与部署验证

新增桌面表单、Core 反馈契约、独立草稿、匿名 HttpClient、ASP.NET Core 接收服务及 SQLite 待同步任务。姓名和联系方式保存在私有数据中，不加入 GitHub 正文或公开回执。真实临时 HTTP/SQLite 测试验证重复提交、丢失响应、服务重启、中文最大长度、并发去重、限流、授权失败与未知 POST 结果核对；WPF 测试验证两项必填、可选信息、非模态窗口、重启重试及草稿保存失败时不发送。

部署验证通过 Windows 真实 FeedbackViewModel → FeedbackClient → 公网可信 HTTPS → 服务器 SQLite，并验证相同编号重试、服务器重启后保存及公开回执隐私。测试 CA 续期和部署钩子演练通过；新接收、代理、续期定时器及原有 Caddy 均保持运行。两条专用部署测试记录已定点删除，未向正式 GitHub 仓库建测试 Issue。

上述初次部署验证时尚未配置 GitHub 授权；同日维护者完成配置后，补充真实建单验证，见下文。串口对跳过不等于真实设备通过。维护与授权见 [反馈部署](feedback-deployment.md)。本地 TRX 证据在忽略目录 .codex_tmp/test-results/final-feedback-validated/。

最终 Windows 验证：构建通过；Core 414 通过 / 1 串口环境跳过，Infrastructure 134 通过，App 96 通过，Feedback.Server 11 通过，总计 **655 通过、0 失败、1 跳过**。默认构建已注入公开 HTTPS 反馈地址。公网最大允许中文场景（5000 字）与描述（20000 字）通过真实桌面调用链保存，未截断；这些部署测试记录已清除。没有实际串口验证。

维护者配置服务端 GitHub 令牌后，Windows `FeedbackViewModel → FeedbackClient → 公网可信 HTTPS → SQLite → GitHub` 完整链路通过：编号 `6e3a76b9-bb5c-40b4-bc8e-986d5d1d654a` 生成 [Issue #5](https://github.com/YIALU/MagnetometerSystem/issues/5)，回执状态为 synced。通过服务器内部 GitHub API 核验场景及描述一致、姓名和联系方式未公开、标签为 feedback / needs-triage；首次重复提交与重启反馈后台后的相同编号重试均对应一条数据库记录和一个 Issue。测试单已关闭，数据库回执保留用于追溯；接收、代理、续期定时器及原有 Caddy 均正常运行。该验证使用真实桌面 ViewModel 调用链，不代表已经发布新版安装包，也未同时连接实际串口设备。
