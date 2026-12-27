# 决策记录

更新日期：2026-12-27。这里只记录用户明确决定或审计/源码证据能支持的边界；未决事项见末节，不在本文件中替用户补做架构决定。

| ID | 决策 | 状态 | 依据 | 影响 |
| --- | --- | --- | --- | --- |
| DEC-001 | 当前唯一现行产品为C#/.NET 10/WPF；Python不作为当前产品栈。 | 已确认 | 用户更正；[Phase0报告](audit/PHASE0_AUDIT_REPORT.md)的源码/项目文件审计。 | 维护Native工程作为产品；Python只按历史兼容、开发或发布工具处理。不得擅自改语言/框架。 |
| DEC-002 | 本地SQLite是点名主存储；Excel为可选导入/导出/显式同步边界，录入热路径不等待Excel或网络。 | 已确认 | [Native架构](../native/docs/ARCHITECTURE.md)、[源码清单](audit/SOURCE_COVERAGE.md)。 | 保持快速输入、显式提交与存储边界；任何扩展需独立业务/数据迁移批准。 |
| DEC-003 | 当前录入通过内存资料快照预览，操作员明确Enter后提交；历史/建议不得自动覆盖当前输入，未识别原文须保留。 | 已确认（实现事实） | Native解析/存储审计及[架构说明](../native/docs/ARCHITECTURE.md)。非本次运行验收。 | 解析器、字段编辑器、提交事务与回归测试均须维护该不变量。 |
| DEC-004 | 保留旧数据兼容和全部现有业务功能；不批准删除功能、旧库或用户数据。 | 已确认（用户保护约束） | 用户任务合同、Phase0功能盘点与[数据兼容证据](audit/ISSUE_INVENTORY.md)。 | 迁移需留源库、隔离备份和回滚证据；未找到调用不是删除许可。 |
| DEC-005 | UI目标是完整软件重设计，主题须支持跟随系统、浅色、深色。 | 已确认（用户合同） | 用户明确合同及[Phase0任务合同](audit/PHASE0_TODO.md)UI矩阵。 | 全页面、窗口/弹窗/组件都纳入信息架构、设计与验收；不是只修旧布局。当前固定浅色不代表完成。 |
| DEC-006 | Python仅属历史代码/旧数据兼容及开发、发布流水线工具；C#产品运行不依赖Python。 | 已确认 | 用户更正、Phase0工作流及源码覆盖审计。 | 保留必要遗留工具和兼容文件；不把Python测试单独通过描述成Native通过。 |
| DEC-007 | 取消素材的声音/语音语义审查；保留现有录屏/麦克风产品功能与测试，不改原视频音轨。 | 已确认（范围取消） | 用户后续指令“声音语音删掉”及本任务的明确解释。 | 不创建声音/语音审查TODO或验收；不得由此删掉应用录屏/麦克风功能，也不得处理原始视频音轨。 |
| DEC-008 | Phase 2 UI 方向：用户确认七项设计选择均为 A。 | 用户已确认的Phase2设计决策 | 用户原话“全部A 然后继续”（2026-11-14）；[信息架构](UI_INFORMATION_ARCHITECTURE.md)第 6 节、[设计规范](UI_DESIGN_SPEC.md)第 8 节；快捷键静态来源 MainViewModel.cs:572、MainView.xaml.cs:262–265，QuickWindow 静态来源 QuickWindow.xaml:23。 | IA 与设计方向按 A 收敛：五个一级入口、右侧常驻详情 / 窄窗可折叠、默认置顶小窗且可关闭、新装默认 FollowSystem、#1769E0 品牌基线、保留现有快捷键并筛选现有字段。仅完成文档决策，不证明功能实现；UI 视觉 / 交互及 Windows、IME、DPI、高对比、色彩对比、快捷键接线 / 冲突、筛选性能均 NOT_VERIFIED。后续依赖、计划与安全范围见 DEC-009 / TODO。 |
| DEC-009 | 继续完成项目目标并保留分项安全闸。 | 用户已明确授权（范围受限） | 用户本轮目标“继续任务直至全部完成”；中央任务[TODO.md](../TODO.md)；Phase0只读基线/功能清单。 | 可继续按TODO依赖、计划与测试闸推进本地C#/WPF源码工作及合成/隔离测试；本授权不替代具体任务依赖、计划/测试/安全闸，也不代表已实现或通过。联网restore/download/sync、生产数据库读写/迁移、真实桌面/外设验收仍分别需要安全门与另行授权；正式稳定发布/publish须另行授权；Git commit和Git push不在本授权内，二者各自均须单独授权；保护既有dirty工作与未跟踪路径，不覆盖或清理。 |
| DEC-010 | 同名Excel目标：用户对所选路径授予显式覆盖授权，确认框默认 `MessageBoxResult.No`。 | 用户已确认（2026-11-14） | 用户选择“授权所选路径”；Microsoft [File.Replace](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace?view=net-10.0)与Win32 [ReplaceFileW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-replacefilew)以路径为替换目标，不接收预期内容/hash/file-ID，故无内容/对象身份CAS。 | 确认提示明确说明提交时将替换所选路径的当前文件，即使确认后文件内容变化仍可能覆盖。该决定是路径级授权，不绑定内容或文件身份；未确认的现存目标不覆盖，竞争新建目标失败关闭。 |
| DEC-011 | Native 场次删除须经不可撤销二次确认，默认按钮为“取消”；取消不改变 SQLite；只删除本地场次及签到，不修改外部 Excel；当前场次删除后切换/创建替代场次；手机收件运行或启停、待确认/审批中及同场 Excel 导出期间阻止删除。 | 用户任务合同；实现有本机自动化与构建证据 | 本次任务验收范围；源码见 [MainViewModel](../native/src/HamCheckin.Native.App/ViewModels/MainViewModel.cs#L547)、[确认流程](../native/src/HamCheckin.Native.App/Views/MainView.xaml.cs#L1187)，测试见 [Core](../native/tests/HamCheckin.Native.Tests/SessionDeleteCoreTests.cs) / [UI](../native/tests/HamCheckin.Native.UiTests/SessionDeleteUiTests.cs)。SDK 10.0.401 Release build 0 errors/50 warnings；`Category!=Hardware` Core 311 + UI 85 = 396/396 passed，0 failed/0 skipped；两项聚焦检查各 1 passed，日志见 [Native README](../native/README.md)。 | 不代表全面桌面 UI 验收；WPF视觉、真实 IME 与可访问性均 NOT_VERIFIED，广泛 UI 计划仍开放。 |

| DEC-012 | Native前置合同：NAT-T004以逐状态SQLite/WAL/SHM/Journal和故障注入矩阵重启设计；ENG-004以旧构造器/fallback/UA/派生元数据/About一致性的兼容矩阵重启设计；ENG-005采用NuGet.org/PyPI、NuGet locked mode、SDK 10.0.401、Python 3.11/3.12哈希锁、Actions SHA人工审查升级、NuGet Audit及固定版pip-audit；LB-T03冲突拒绝并保留源；LB-T07显式旧源选择与只读预检合同；NAT-T018仅持久化既有快捷动作、保留Enter提交/Ctrl+E导出、不加快捷键、撤销仅回滚用户显式应用的呼号记忆/候选提示，不撤销普通手动输入或已提交记录。 | 用户已确认（2026-11-28；本合并记录仅NAT-T004完成本机合成验收，其余子项仍待各自实现/验收） | 用户逐项选择；NAT-T004验收范围见DEC-014及TODO，其余子项状态按TODO逐项记录。 | 仅NAT-T004完成所述本机合成验收，不代表其它子项、生产迁移/恢复或真实桌面验收完成；ENG-005网络restore/scan仍须另行授权。 |
| DEC-013 | 专项操作授权：允许本地真实麦克风测试及下载/安装Windows SDK用于ABI头文件核验。 | 用户明确授权（2026-11-28；受限范围） | 用户在专项授权问题中选择“真实麦克风测试”和“下载/安装 Windows SDK”。 | 不含声音/语音语义审查、远端GitHub Actions、ENG-005联网restore/scan、生产数据、发布或更新安装；这些仍需单独授权。 |
| DEC-014 | Native备份恢复合同：恢复只写入 `AppPaths.BackupRoot/native/restored` 独立副本，不覆盖/激活活动数据库；备份不加密、UI显示警告、无限保留且不自动删除。 | 用户明确决定（任务 #242）；NAT-T004本机合成验收完成 | 用户在 #242 确认的合同；`NativeBackupTests.cs:471-519`逐表定义/列/所有行值及submission_id/sequence对账，`:852-873`拒绝损坏/SHA失败，`:876-891`仅以 `BeforeSnapshot` 注入“disk-full”故障并证明不发布、留下unpublished staging，`:992-1009`占用目标保留sentinel；构建/Core/UI聚焦日志见[Native README](../native/README.md)。 | 仅代表NAT-T004合成隔离SQLite范围；不构成真实磁盘空间耗尽、生产灾难恢复、真实桌面UI/DPI/IME/读屏或设备验收。 |

| DEC-015 | 训练数据合同：样本与正式数据同库不同表（`SchemaVersion` 3→4 纯增量、无 `checkins`/`sessions` 外键、清空训练数据不涉点名记录）；收集/贡献/公开呼号三层开关默认全关；七字段「备注」复用 `unmatched`，不新增 `checkins` 列；提交即视为用户确认；无原始输入时禁止反填（`rawInputAvailable=false` + 空串）；众包上传需用户自建 Cloudflare 后端，未部署即保持禁用；客户端不持管理密钥/数据库凭据，贡献令牌本机随机生成、服务端只存 SHA-256；推理接口本版本只定义 `IInferenceService` 与 `NullInferenceService`，不接 UI、不接第三方 AI API、不引入 ONNX 运行库。 | 用户明确要求（2026-12-20）+ 实现事实 | 用户本轮需求原文（过渡小版本、众包完全自愿、默认关闭、不实现假 AI、客户端无凭据）；契约 `training-data-contracts/01-architect.md`；实现见 `Core/Training/**`、`App/TrainingUploadService.cs`、`server/cloudflare/**`；测试 69 条（Core 58 / UI 11）+ 服务端 27 条通过。 | 仅代表本机合成 SQLite 与本地 Worker 单测范围；真实 Worker 部署/联调、真实桌面点击、DPI/IME/读屏、真实用户样本分布均 NOT_VERIFIED。旧备份（schema 3）仍可恢复：备份校验只比对「快照与它自身 manifest」的版本（`NativeBackupService.cs:556`），恢复只写未激活副本；该副本被打开时才自动升级到 schema 4。 |

| DEC-016 | ① 训练数据隐私协议升级为版本 2（`TrainingConsentPolicy.CurrentVersion = "2"`），首次开启收集/贡献须在弹窗中滚动到底后明确同意，旧版同意（`"1"`）启动时失效（关闭采集、暂停贡献并清空待上传队列），上传侧只接受最新版本同意；② 匿名使用统计采用「随机安装 ID + 应用版本 + 平台（`win-x64`）」每天至多一次心跳（`POST /v1/usage:ping`），默认开启、可随时关闭；服务端只存加盐哈希与聚合统计，不存 IP/安装 ID 原文。 | 用户批准（2026-12-27，v1.0.25 发布范围） | 用户批准 v1.0.25 版本升级与隐私/统计变更；实现见 [TrainingConsentPolicy](../native/src/HamCheckin.Native.Core/Training/TrainingConsentPolicy.cs)、[TrainingServiceDefaults](../native/src/HamCheckin.Native.Core/Training/TrainingServiceDefaults.cs)、[UsageHeartbeatService](../native/src/HamCheckin.Native.Core/Training/UsageHeartbeatService.cs)、[PrivacyAgreementWindow](../native/src/HamCheckin.Native.App/Views/PrivacyAgreementWindow.xaml.cs)、[TrainingViewModel](../native/src/HamCheckin.Native.App/ViewModels/TrainingViewModel.cs)、[TrainingUploadService](../native/src/HamCheckin.Native.App/Infrastructure/TrainingUploadService.cs)、[index.js](../server/cloudflare/src/index.js) 与 [0002_usage.sql](../server/cloudflare/migrations/0002_usage.sql)。 | 旧同意版本启动即失效，需重新确认后才能采集或上传；拒绝协议不影响点名、导出等核心功能。统计不发送呼号、点名记录、原始输入或任何个人信息；IP 仅以加盐哈希用于限流（3 天后清理），`usage_installs`/`usage_daily` 保留 365 天，管理端 `GET /v1/admin/usage` 需 `ADMIN_TOKEN`。真实桌面点击、多机联网与真实样本分布未在开发端验收（NOT_VERIFIED）。 |

## 尚待确认（不得默认为决定）

| 主题 | 当前状态 | 依据/后续 |
| --- | --- | --- |
| 版本权威、1.0.20候选、分支1.0.5清单与远端稳定版本关系 | 待确认/远端未核验 | [问题索引](ISSUE_INVENTORY.md)、ENG-004/LB-T11；本次不查远端、不切发布指针。 |
| 旧库完整字段/表映射、生产迁移/回滚与灾难恢复保证 | 部分已核验；剩余事项未验收 | NAT-T004仅在合成隔离SQLite范围完成本机备份/恢复验收；NAT-T005/006/007、真实历史库迁移与生产恢复仍未验收。参见[DEC-014](DECISIONS.md)、[TODO](../TODO.md)与[Native证据](../native/README.md)。 |
| 同名Excel输出授权与失败恢复 | 路径级授权已确认（DEC-010）；失败恢复仍待验收 | [问题索引](ISSUE_INVENTORY.md)、NAT-T002/T003、ENG-010/012。 |
| QTH详细包来源、MIIT真实全量同步和外部数据许可 | 待确认/部分实现 | NAT-T012/T013、PLAN-P3-CATALOG；网络操作需另行授权。 |
| 角色模型、QSO/ADIF、新增业务字段 | 未确认 | 无足够源码/用户证据，不列为当前产品范围。 |
| 备份保留/加密策略与灾难恢复保证 | 策略已确认；生产灾难恢复保证未验收 | 用户已确认：备份不加密、UI警告、无限保留且不自动删除（DEC-014）；NAT-T004仅合成隔离SQLite本机验收，生产恢复演练仍未完成。 |

修改本记录前，核对[项目上下文](PROJECT_CONTEXT.md)和原始证据；新记录须给出来源、状态和对当前行为的影响。
