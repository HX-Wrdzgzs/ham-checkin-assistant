# AGENTS.md：项目协作与工程规则

本文件是仓库规则入口；长期事实、证据和未决事项以[项目上下文](docs/PROJECT_CONTEXT.md)、[中央任务](TODO.md)、[决策记录](docs/DECISIONS.md)和[问题索引](docs/ISSUE_INVENTORY.md)为准。审计细节见[Phase0综合报告](docs/audit/PHASE0_AUDIT_REPORT.md)。

## 01 项目简介

本仓库维护江苏省中继 HAM 智能点名录入助手。当前唯一现行产品是 C# / .NET 10 / WPF Windows 桌面应用。README中Python产品介绍属于历史叙述，与用户确认及Phase0源码审计不一致；不要据此改变现行产品判断，也不要擅自重写历史文件。

## 02 软件用途

产品用于现场点名：将操作员输入的呼号、QTH及相关设备/信号字段解析为记录，保留原始文本和未识别内容，并由操作员明确提交。场次、记录浏览/编辑、资料查询、可选Excel导入导出/同步、更新和现有录屏/麦克风功能均属于需保护的业务范围。不要假设主持人/参与者等角色模型已正式定义。

## 03 技术栈

- 产品：C#、.NET 10、WPF；App目标框架为 `net10.0-windows`，Core及相关库使用.NET 10。
- 本地存储：SQLite；既有NuGet依赖按已安装版本复用。不要改框架、语言、数据库或发布通道，除非用户逐项批准。
- Python只作为历史代码/旧数据兼容格式、开发或发布流水线工具；不是当前产品运行时。产品目标机不应因运行C#应用而需要Python。

## 04 目录与资料

- `native/src/HamCheckin.Native.App`：WPF应用、视图、ViewModel、更新与媒体入口。
- `native/src/HamCheckin.Native.Core`：解析、目录快照、SQLite存储、导入导出与业务逻辑。
- `native/tests`：Native自动化/单元测试；`native/src/HamCheckin.Native.Benchmarks`：基准工具。
- `native/docs`：Native架构、验证与用户资料；`docs/audit`：Phase0冻结审计证据；`docs/triage`：限定范围素材分诊记录。
- 根目录README及历史Python目录可能保留旧产品/工具材料。改动前先检查归属和Git状态；不因“旧”而删除。

## 05 核心模块与调用路径

快速输入草稿由Native解析器结合内存中的 `CatalogSnapshot` 产生预览；操作员显式按Enter后才向 `NativeStore` 执行短SQLite事务。解析、目录装载、Excel/网络任务不得阻塞录入热路径。主要模块边界见[Native架构说明](native/docs/ARCHITECTURE.md)及[源码覆盖](docs/audit/SOURCE_COVERAGE.md)。

## 06 业务规则与功能保护

- 预览不得自动改写输入框、覆盖后续草稿或悄悄替换已确认字段；未知型号、未识别token和原始输入须保留，字段修正由用户明确选择。
- 场次和记录关系、结束场次只读、导出固定会话、失败不丢已写入SQLite的记录等不变量必须按存储与UI两侧验证。
- 保留现有业务功能、历史导入兼容、撤销/补同步/画像/资料包/更新等能力；未验收或未找到调用不构成删除授权。不得引入未确认的QSO/ADIF数据范围。
- 用户已取消素材声音/语音语义审查；不得重新建立这类审查任务、改原视频音轨或据素材推断当前产品缺陷。此取消不代表删除现有录屏/麦克风功能或相关测试。

## 07 架构与数据边界

SQLite是本地记录主存储；Excel是可选导入、导出和显式同步边界，不是点名热路径依赖。历史SQLite源库由兼容迁移读取，源库须保留。CatalogLoader对旧库只读加载有限别名，不代表完整迁移。外部GitHub Release、MIIT目录和可选QTH地点包的实现、远端状态和完整性验收须分别标明；不得统称“在线已验证”。

## 08 编码与依赖卫生

先用标准库，再复用仓库已验证实现，再复用已安装依赖；新增依赖须有必要性说明。不要重复造解析、目录、下载或发布机制。一个调用者不新建接口/工厂/注册表/配置旋钮。改动必须删除自己造成的死代码、未使用参数/导入；不吞错误、不删除XAML事件/接口参数来伪清理。不要留下TODO/FIXME或注释掉的代码。

XAML 不得出现数字字号、数字圆角或字面量字体族：字号与文本相关高度一律引用 `App.xaml` 令牌并用 `DynamicResource`（由 `Infrastructure/FontScaleService.cs` 按 Windows 文本缩放写入运行时值，100% 时取值与基准相同），圆角走 `ControlCornerRadius`、字体族走 `BodyFontFamily`；`UiPhaseGuardContractTests` 静态守护该规则。字体缩放与多屏工作区钳制分别统一走 `Infrastructure/FontScaleService.cs` 与 `Infrastructure/WindowPlacement.cs`（后者复用既有 `System.Windows.Forms.Screen`，不另造 Win32 互操作、不加新依赖）。

## 09 UI设计合同

目标是全软件完整重设计，而不只是修旧布局或换色。跟随系统、浅色、深色三主题已确定。Windows 10/11、最小化/最大化/还原、100/125/150/200% DPI、多屏/混合DPI、字体缩放、焦点/键盘/真实IME/读屏/高对比均须纳入真实验收。简洁桌面工具风格，单品牌强调色，表格/列表优先；状态要覆盖 Default、Hover、Pressed、Focus、Selected、Disabled、Loading、Success、Error、Empty、Offline。动画只用于短状态反馈且不得阻塞工作。当前固定浅色实现不是主题合同已完成的证据。

## 10 测试与验收

- 先选最窄且能证明变更的测试；静态检查、构建、单元测试、UI实测和正式发布证据不可互相替代。
- 对文档以相对链接、任务ID、状态和差异范围验证；产品改动按相关Native xUnit/UI测试及独立数据对账验收。
- PASS、FAIL、BLOCKED、SKIP、NOT_RUN分开记录；绑定提交/dirty状态、SDK、平台和被测产物。截图/旧报告/历史Python测试不能证明当前Native UI通过。
- 普通 PR 与 main push 已配置独立 Windows/.NET 10 Native job（Core 与 `Category!=Hardware` UI 测试），历史 Python matrix 保留；远端 CI 已有通过证据：main `e07d616` 的 run 52111471072 三个 job 均 success（2026-12-27，Native (.NET 10)、test 3.11、test 3.12）。本机静态配置、Release build/Core tests 与合成故障注入另有本地证据。小屏/受限桌面 CI runner 会把窗口宽度钳制到 <1100 且 `SystemParameters.ClientAreaAnimation=false`，对应 UI 测试已按实际宽度判定与发现期静态跳过；真实桌面矩阵（高 DPI/多屏/Win10/读屏/IME/高对比）仍不得据此称为已验收。

## 11 构建与运行

Native解决方案为 `native/HamCheckin.Native.sln`。现有本机命令见[Native README](native/README.md)，需按.NET 10 SDK执行。restore/build/test、桌面启动、网络同步、真实设备/生产库测试均可能产生副作用；按任务授权后运行并保存日志。本次纯文档任务不要求运行产品构建/测试。

## 12 数据安全、隐私与迁移

不上传用户资料、生产数据库、私密原始素材或未脱敏日志。数据库迁移/恢复前先使用隔离副本和一致性备份；实际生产数据操作必须有专项授权。不得删除/覆盖旧SQLite库、用户Excel、原始视频/音轨、设置或既有diff。仅文档事实不足以证明备份恢复已验收。

## 13 明确禁止

未经用户批准不得更换语言/框架/数据库、删减业务功能、改生产数据、联网发布/切稳定指针、运行破坏性脚本、清理或覆盖用户已有修改。不得把历史素材当产品回归，不得把假设写成事实，不得在本次文档任务修改源码、配置、数据库或原始媒体。

## 14 文档维护

新事实须有来源和证据类别。每次任务开始阅读本文件、[项目上下文](docs/PROJECT_CONTEXT.md)和[TODO](TODO.md)；完成后同步TODO与CHANGELOG，并按变化更新CONTEXT/AGENTS/DECISIONS/ISSUE索引。CHANGELOG只记录已发生且已核验的变更，不记计划、未运行测试或尚未修复风险。Phase0审计文件是冻结依据，不直接覆盖。

## 15 工作流程

开始前：检查Git状态及任务授权，定位已有实现/测试，区分事实、当前实现、计划、推测、待确认；先读源文件及对应审计证据。实施时：限于获准文件，保持最小diff、保护dirty/未跟踪文件，依标准库→仓库→依赖顺序复用。完成时：执行最窄验证，检查链接/状态/差异和意外文件；如实记录未做事项及风险。未获批准的下一阶段只保持TODO，不自行推进。
