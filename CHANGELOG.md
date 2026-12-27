# 变更日志

## 未发布

### 新增

- 2026-12-27：v1.0.25 训练数据与隐私更新（源码 1.0.25）。① 新增训练数据与匿名统计共用的默认服务地址 `https://hamtrain.2338680148.workers.dev`（`TrainingServiceDefaults`）：设置页服务地址未显式修改时默认填入，显式清空并保存后保持为空=禁用上传（`training.contribution.endpoint_touched`）。② 隐私协议升为版本 2（`TrainingConsentPolicy.CurrentVersion = "2"`）：新增 `PrivacyAgreementWindow`，协议正文须滚动到底「我已阅读并同意」才可用，首次开启「训练数据收集」或「参与众包贡献」时弹出；旧同意版本（`"1"`）启动即失效（关闭采集、暂停贡献并清空待上传队列），`TrainingUploadService` 只接受当前版本同意，`AcceptConsentAsync` 写库失败不开启。③ 新增匿名使用统计：`UsageHeartbeatService` 每天至多一次（UTC）向 `POST /v1/usage:ping` 发送 `{"schema":"hamcheckin.usage.ping/1","installId":"<随机UUID>","version":"<应用版本>","platform":"win-x64"}`，失败不抛、不阻塞热路径；设置键 `usage.analytics.enabled`/`usage.install_id`/`usage.last_ping_day`，设置页新增独立「匿名使用统计」卡片（默认开启、可关闭，关闭时取消在途心跳）。④ Worker 新增 `POST /v1/usage:ping` 与 `GET /v1/admin/usage?days=N`（需 `ADMIN_TOKEN`）及 D1 迁移 `server/cloudflare/migrations/0002_usage.sql`（`usage_installs`/`usage_daily`，只存加盐哈希与聚合统计，365 天保留）。⑤ 新增/更新客户端与 Worker 测试，同时更新 README、用户手册、决策记录（DEC-016）与发布说明。
- 2026-12-20：新增「训练数据收集 + 众包贡献 + 模型接口预留」（源码 1.0.23，**未发布**）。客户端：`SchemaVersion` 3→4 纯增量迁移，新增 `training_samples` / `training_sample_edits` / `training_upload_queue` / `training_settings` 四表（不对 `checkins`/`sessions` 建外键，删除训练数据不影响点名记录）；设置页新增「模型训练数据」卡片（收集 / 贡献 / 公开展示呼号三层开关，默认全关，贡献需地址 + 一次性隐私确认）；新增第 7 页「训练数据」（统计、按场次/来源/确认/上传状态筛选、七字段编辑、删除、清空、JSONL 与按场次导出）；提交与字段编辑处采集样本，`rawInputAvailable=false` 时原始输入留空、不反填；`TrainingUploadService` 断网退避、422/413 拆半重试、429/5xx 记 `RetryWait`，采集与上传都在提交事务之外、失败不影响点名；`IInferenceService` + `NullInferenceService` 只定义契约（不接 UI、不伪装结果）。服务端 `server/cloudflare`（Workers + D1 迁移 + wrangler + 中文部署教程；去重/限流/审核/PII 兜底齐全，客户端不含管理凭据），**未部署真实账号，上传默认禁用**。SDK 10.0.401 Release build 0 errors；新增 83 条测试（Core 66 / UI 17，含真实 WPF 窗口）全通过；既有回归 `NativeStoreTests|NativeBackupTests` 37/37、`UiTokenContractTests|StartupAttribution` 19/19；服务端 `node --test` 27/27，满批 50 条 D1 往返 7 次。两轮复审（服务端 5 Major、客户端 1 Critical/5 Major）均已修复并定向复验：打码覆盖 `Edits`/`Parsed.Raw`/`Candidates`、撤回优先 `serverSampleId` 且 `withdrawn==0` 判失败、改公开署名即重注册、配置类 4xx 不再永久判死。真实 Worker 联调、真实桌面点击、DPI/IME/读屏未验证。

- 2026-12-20：为 Native 引入 OSI Attribution Assurance License（AAL）许可与「每次启动」署名：主窗内容区底部署名条（默认可见、约 8 秒后淡出，尊重设置里的「关闭动画」；`IsHitTestVisible=False`、`Focusable=False`，启动焦点仍在快速点名输入框）、侧栏常驻三行署名、「关于」改为「原作者 / 开发与维护：BA4THG（HX-Wrdzgzs）」与「致谢：BD4RFG」；安装器 `[Files]` 增装 `legal\` 法律文本，`.asc` 与公钥用 `skipifsourcedoesntexist` 以便签名后就位。SDK 10.0.401 Release build exit 0（0 errors）；`StartupAttribution` + 关于页 10/10 通过，署名契约类连跑两次 6/6；bin 构建产物与临时单文件自包含发布产物均 `ExitCode=0`，3 秒截图署名条可见、11 秒截图已淡出；`release\native-publish` 旧构建入口未被破坏。本机无 Inno Setup → 安装脚本未编译验证（NOT_RUN）；真实桌面/DPI/IME/读屏矩阵未验证。

- 2026-12-04：完成 NAT-T018 快捷键持久化与建议撤销：独立 `config.json` 快捷键节、手势规范化/作用域冲突、启动加载后注册、注册→保存→提交与失败回滚/未知状态、QTH/呼号提示建议撤销（绑定草稿 revision/rawText，不触 Store/文本）。SDK 10.0.401 Release build 0 errors/85 warnings；定向 75/75、最终全量 545/545。真实 WPF 桌面/OS 全局热键未验证。

- 2026-11-17：为 Native WPF 添加 FollowSystem/Light/Dark 主题偏好、高对比优先与全窗口动态语义资源，并加入本地偏好持久化和合成测试。SDK 10.0.401 Release build exit 0（0 errors）；保留的 Release 构建日志含 54 行原始 warning 诊断记录（包含项目重复发出的诊断行），按项目/文件/行/列/代码/消息组合去重后，共 27 条项目范围内的不同诊断，涉及 8 种诊断代码；Category!=Hardware 测试 303/303 通过，correctness review 0 Critical/0 Major。真实 AppsUseLightTheme 通知映射及桌面矩阵仍 NOT_VERIFIED/NOT_RUN；NAT-T022 保持开放。
- 2026-11-20：为 Native WPF 侧栏展示用户提供的完整海报，并配置 EXE 多尺寸 ICO 与窗口海报图标；为避免 WPF 解码 ICO 时启动崩溃，窗口图标使用已打包 JPEG。SDK 10.0.401 Release `--no-restore` 构建通过；隔离启动后侧栏海报未裁切、标题栏品牌图标可见。
- 2026-11-22：完成 Native 主界面页面切换与五个二级窗口入口过渡：页面 180 ms、窗口 160 ms 的淡入+位移，统一由 `WindowMotion` 处理，尊重 `SystemParameters.ClientAreaAnimation` 与“过渡动画”开关；快速切页可取消，结束无回跳。新增 WPF UI 测试覆盖启用、禁用和快速切换；SDK 10.0.401 Release `--no-restore` 构建 0 errors，`Category!=Hardware` 测试 Core 250 + UI 55 = 305/305 通过。硬件/真实网络/生产迁移/安装发布未运行。
- 2026-11-22：为快速点名页和快速小窗加入呼号历史记忆：从已确认 `checkins` 按呼号派生 QTH/设备/天线/功率字段提示，半透明 chip 仅在显式点击时逐字段应用，不改输入框原文、不自动提交；支持撤销并在输入修订变化后失效。SDK 10.0.401 Release 构建 0 errors，`Category!=Hardware` 测试 Core 253 + UI 64 = 317/317 通过；隔离界面截图确认提示行可见。

- 2026-11-25：加入手机内网点名 S2 服务骨架：Kestrel/LanServer、7 个回环端点、PIN/令牌、内存待确认队列与 PC 批准后才写 SQLite、内嵌手机页；App 尚未引用或自动启动。SDK 10.0.401 Release 构建 0 errors；LAN 66 + Native 308 + UI 64 = 372 passed / 0 failed / 0 skipped。真实 LAN、S3 收件页和手机实测未完成。

- 2026-11-26：接入“手机收件”PC 页面：显式启动/停止私网服务、地址/端口/PIN/URL、已连接手机、待确认列表、逐条确认/拒绝和快速页待确认提示；批准前不写 SQLite，`WriteCommitted` 不显示为已确认，App 运行时包含 `Microsoft.AspNetCore.App`。SDK 10.0.401 Release 构建 0 errors；Native 308 + UI 70 = **378/378 passed**。真实手机/局域网联调、自包含发布体积和现场验收仍未完成。

- 2026-11-26：为「手机收件」加入扫码连接：运行时显示二维码，内容为手机页面 URL + `#pin=本次PIN`（fragment 不发送到服务器）；手机扫码打开后自动填入 PIN，仍需手点连接；停止或轮换 PIN 会清空旧二维码。使用 QRCoder 1.6.0（MIT，仅 App 引用，只生成 PNG）。SDK 10.0.401 Release 构建 0 errors；Native 308 + UI 74 = 382/382 passed；真机扫码仍未验证。
- 2026-11-27：调整「手机收件」页面说明，将扫码设为首选连接方式，说明 PIN 自动填入及仍需手动点击“连接”，并保留手动输入地址/PIN作为备用；保留私有局域网、未加密 HTTP 风险及 PC 明确确认后写入 SQLite 的提示。
- 2026-11-28：完成 UI 截图子集：字体/圆角按钮样式、记录列表列对齐、手机收件页改名及服务状态驱动按钮、旧标签移除与二维码空状态；并实现/验证场次永久删除（默认取消的不可撤销确认、取消无副作用、仅删除本地 SQLite 场次/签到/审计记录且不改外部 Excel；手机收件运行/启停、待确认提交、审批中及同场 Excel 导出时阻止删除，删除当前场次后选择或创建替代场次）。SDK 10.0.401 Release build exit 0（50 warnings/0 errors）；`Category!=Hardware` Core 311 + UI 85 = **396/396 passed**（0 failed/0 skipped）；聚焦取消无副作用和合成 `.xlsx` SHA-256 不变检查各 1 passed。真实 WPF 桌面视觉、IME、可访问性 NOT_VERIFIED。
- 2026-11-29：完成 Native 备份恢复 NAT-T004 本机合成隔离验收：恢复写入 `AppPaths.BackupRoot/native/restored` 独立副本，不覆盖或激活活动数据库；备份不加密、UI 显示警告、无限保留且不自动删除。Core 聚焦 `NativeBackupTests` 32/32 passed（0 failed/0 skipped），UI 聚焦 `NativeBackupUiTests` 5/5 passed（0 failed/0 skipped）；Release solution build exit 0（0 errors/80 warnings）。快照按SQLite定义、列、所有行/值及submission marker对账，manifest校验表计数、SHA-256、quick_check与FK violations；损坏/SHA不符和占用目标拒绝。`BeforeSnapshot` 注入的“disk-full”只证明操作不发布并留下未发布 staging；这是合成故障注入，不是真实磁盘空间耗尽测试。仅覆盖合成隔离SQLite，不代表生产迁移/灾难恢复或真实桌面UI/DPI/IME/读屏/硬件验收；NAT-T005/006/007仍开放。审查边界：WAL `journal_mode` PRAGMA位于schema事务之外，失败回滚不保证撤销持久WAL切换；没有独立的Initialize事务中途取消测试，已有 `NativeBackupTests.cs:316-349` 仅覆盖预取消后重试。日志见 [Native README](native/README.md)。

### 修复

- 2026-12-27：#370 CI 修复——`native/tests/HamCheckin.Native.UiTests/QuickInputUiTests.cs` 与 `StartupAttributionUiTests.cs`（仅测试文件，产品源码零改动）：① 两个页面过渡动画测试改用发现期静态跳过特性 `ClientAreaAnimationFactAttribute`（`SystemParameters.ClientAreaAnimation=false` 时 Skip；xUnit 2.x runner 不支持运行期 `SkipException` 动态跳过，CI runner 上原会记为失败），并删除 `RequireClientAreaAnimation()`；切页采样前先逐页预热布局/渲染（首次切到某页开销可超过 180ms 过渡时长会跳完动画时钟，采样不到中间值）。② `WpfDispatcherFixture.Run` 捕获 UI 线程上抛出的断言异常并在测试线程 `ExceptionDispatchInfo` 原样重抛（此前未处理异常直接中止 testhost）。③ `HeaderActionsStayInsideClientBoundsAcrossSupportedWindowWidths` 窄布局判定改用 `view.ActualWidth < 1_100`（受限桌面把请求的 1440/1280 窗口宽度钳制到 <1100，按请求宽度判定会误报）。④ `StartupAttributionUiTests.SidebarAttributionShowsAllThreeElementsInWideLayout` 给 `MainView` 显式 `Width=1440/Height=900` 并断言 `view.ActualWidth >= 1_080`（CI runner 钳制 Window 宽度后不再误进窄布局；800 宽窗口下实测宽布局仍成立）。⑤ `ApplicationRecordingNeverFallsBackToACoveringDesktopWindow` 抓帧改为在 5 秒内轮询到目标窗口绿色内容再断言（`PrintWindow(PW_RENDERFULLCONTENT)` 依赖 WPF 首帧呈现，负载高的 CI runner 偶发抓到未合成的空帧，run 52112477570 实测）。验证：隔离工作树 Release 构建 0 errors，UiTests `Category!=Hardware` 299/299 通过（46s）。

- 2026-12-27：修复应用内「检查更新 → 下载并更新」后程序退出但不替换不重启：`native/src/HamCheckin.Native.App/Views/AboutWindow.xaml.cs` 的 `NativeUpdateInstaller` 命令行由 `/d /c "script" "src" "dst" pid` 改为 `/d /s /c ""script" "src" "dst" pid`（此前 cmd 在 `/c` 且引号多于 2 个无 `/s` 时剥掉首末引号致脚本从未执行，PowerShell 实测 exit=1「文件名、目录名或卷标语法不正确」，而 `AboutWindow` 已 `Shutdown(0)` 让用户看到程序自退）；脚本等待循环里的 `timeout /t 1 /nobreak >nul` 在 `CreateNoWindow` 无控制台下立退（实测 rc=1、0.4s）改为 `ping -n 2 127.0.0.1 >nul`（实测等待约 1.5s 且输出被吞）；新增 `internal static NativeUpdateInstaller.BuildArguments` 与 UI 测试 `NativeUpdateInstallerBuildArgumentsKeepsQuotedScriptAndPaths`（1/1 通过）；验证：Release 构建 0 errors（25 个警告，均不涉及本次改动文件），UI 测试过滤 `NativeUpdateInstallerBuildArgumentsKeepsQuotedScriptAndPaths` 1/1、`AboutWindow|AboutReleaseNotes|NativeUpdateInstaller` 4/4 通过。未改产品其他行为。

- 2026-12-27：#310 测试基础设施——`native/tests/HamCheckin.Native.UiTests/QuickInputUiTests.cs` 的共享 fixture `WpfDispatcherFixture` 新增静态构造函数设 `HAM_CHECKIN_NATIVE_UI_TEST=1`（仅测试文件 +6 行，产品源码零改动），使 UI 测试即使不经 README 指定环境变量也不再走 `App.OnStartup` 真实启动路径（此前会弹真实主窗/命中单实例互斥窗并致 `Dispose` 10s Join 超时）。验证：无环境变量下过滤 `ThemeServiceTests` 12/12（33ms，2s）、全量 UI 287 通过 + 3 硬件门控跳过 0 失败（43s），150ms 轮询期间 HAM 窗口 0 次；显式 env=1 回归 12/12；Release 构建 0 errors；reviewer 正确性 approve（0 Critical/0 Major/0 Minor，2 Nit 可选）。

- 2026-12-27：修复 `release.py` 未把发行说明写入备用更新清单，导致旧版 1.0.22「检查更新」在 GitHub API 超时/限流回退 `updates/latest.json` 时显示「该 Release 没有附带更新说明。」的问题：`_changelog_notes` 优先读取 `release-notes/v<version>.md`（与 GitHub Release 正文同源，缺失或为空时回退既有 CHANGELOG `## <version>` / `## HX-HAM-<version>` 小节逻辑）；`tests/regression/test_release_prepare.py` 新增 3 条自包含用例（优先 release-notes、回退 CHANGELOG、均缺失返回空），`python -m unittest tests.regression.test_release_prepare -v` 8/8 通过；为 `updates/latest.json`（v1.0.23）追加 `release_notes`（3446 字符，与 `release-notes/v1.0.23.md` 一致），其余 6 字段未改。

- 2026-12-27：P5 轮八 100% 文本缩放基线实机补验（未改任何系统设置，隔离 data-root `%TEMP%\p5-live`，Win11/单显示器，Release）：①Records 页 100% compact 收起/展开两态布局正常（#359 修复在 100% 基线回归 PASS）；②#348 PASS（双击 Catalog 省略单元格「八重洲 FTM-400…」打开「型号详情（全文）」显示完整「八重洲 FTM-400XD」，「收起」可关）；③#353 PASS（三消费方下拉显示 DisplayName：麦克风页、设置页备份包「#1 · 2026-12-27 00:42:57」、LAN 监听地址「10.0.0.20 · 以太网 5」）；④#354 PASS（录入 1 条→导出 Excel→保存对话框默认名「第1场点名-2026-12-25.xlsx」→落盘→状态栏「已导出 1 条；Excel 不包含未识别列」，xlsx 内容核验含表头与记录行）；⑤#355 次级判据 PASS（全部场次→场次 #3→回全部场次选择框均非空，离开再回保留选择）；⑥#310 根因定位：UI 测试未带 README 要求的 `HAM_CHECKIN_NATIVE_UI_TEST=1` 时，共享 `WpfDispatcherFixture` 内的 `NativeApplication` 走真实启动路径（testhost 弹出真实主窗；有 HAM 实例时命中单实例互斥弹窗阻塞），导致 `Dispose` 10s 超时（无 env 时仅过滤 12 通过+12 清理失败、全量 287 通过+129 清理失败）；带 `HAM_CHECKIN_NATIVE_UI_TEST=1` 后同一过滤 12/12（31ms，实例运行中）、全量 287 通过+3 硬件门控跳过 0 失败（40s，无 HAM 窗口）。本轮未改任何产品/测试源码；是否让 fixture 自行设置该变量待裁定（同日后续已批准并修复，见上一条 #310 条目）。仍 NOT_VERIFIED：200% 实机视觉复验（用户禁止改系统缩放）、多屏/混合 DPI、Win10、读屏、系统 DPI 125/200%。

- 2026-12-26：P5 轮七与测试基础设施：①#313 测试并行 SQLite 连接池隔离——`native/tests/HamCheckin.Native.Tests/AssemblyInfo.cs` 与 `native/tests/HamCheckin.Native.UiTests/AssemblyInfo.cs` 设程序集级 `[assembly: CollectionBehavior(DisableTestParallelization = true)]`，隔离产品侧 `NativeStore.cs:1650` 进程级 `SqliteConnection.ClearAllPools()` 与并行测试类交叉清池导致的偶发 `ObjectDisposedException: SQLitePCL.sqlite3`（Native.Tests 全量连跑 5 轮 443/443、0 flake；UiTests 原并行两类 `SuggestionUndoTests`/`TrainingUploadServiceTests` 纳入串行）。②#359 记录页 200% 文本缩放窄窗布局崩溃：`RecordsPage` 的 compact 阈值改为 `1_180 × (FontSizeInput/20)`，compact 态工具栏（含「导出」）移至页头第二行独占全宽、标题 `SizeChanged` 重评布局；新增 200% compact 收起态回归 Fact 与 200% 宽窗（1180/1440）Theory；Release build 0 errors；UiTests 全量 290（287 通过+3 硬件门控跳过）0 失败、Native.Tests 443/443。③实机核验（Win11/单显示器 2560×1440，隔离 data-root）：高对比开/关实机生效并还原（切深色高对比→关后回浅色）；轮六 4 项中 #355/#353 麦克风页 PASS、#354 暴露上述 #359（修复前截图确认）、#348 因桌面提升权限窗口遮挡 BLOCKED；修复后 200% 实机视觉复验未进行（用户限制不改系统文本缩放，NOT_VERIFIED）。

- 2026-12-26：P5 轮六：同日轮五条目的四项待裁定残留经用户裁定（#348 选详情面板/双击入口）后全部修复。①Training 场次筛选选择框空白（a0338 于 200% 确证）：`RebuildSessionOptions` Clear→Reset 后重赋值的新实例与字段旧值 record 等值，`SetProperty` 等值 no-op 不发 PropertyChanged 致选择不恢复；修复为重赋值后无条件触发 `OnPropertyChanged(nameof(SelectedSessionOption))`——防御性修复，TwoWay 写回/不写回两种世界均恢复选择、无循环。②Recording/Lan/Settings 三页下拉残留 `DisplayMemberPath`（自定义模板与 DMP 互斥，对象项显裸 ToString）：逐页改 `ItemTemplate`（麦克风/局域网地址/本地备份选项模板，绑定真实 `DisplayName`/`Display` 属性），不动 `App.xaml` 全局 ComboBox 模板，功能下拉 DMP 残留=0。③Catalog 省略单元格全文路径（设计合同：省略文本须全文可达）：新增 Row5 详情面板 `CatalogDetailsBorder`（默认 Collapsed、全文 Wrap 无 Trimming）+ DataGrid `PreviewMouseDoubleClick`（cell.DataContext ?? SelectedItem→DeviceCandidate 开详情，e.Handled），单击选中行为不变。④Records 导出按钮半裁（a0290/a0296 于 150% 观察）：工具栏四按钮收入 `WrapPanel`，`UpdateDetailsLayout` 于 compact 且详情展开时切按钮列星宽防裁切，宽态保持 Auto 单行（100% 合同不回归）。证据：.NET 10 SDK Release 构建 0 错误、改动文件零新警告；`Native.Tests` 443/443；`UiTests` 284 通过 + 3 硬件门控跳过 = 287，0 失败 0 flake（轮六新增 7 条：TrainingSessionSelection 2、ComboItemTemplateDisplay 3、CatalogFullTextEntry 1、RecordsToolbarOverflow 1）；implementer→tester→reviewer 反馈环全绿（reviewer approve，0 Critical/0 Major；#356 `FindParent` 去重复验 16/16）。实机 200% 抽验 NOT_VERIFIED（如实 BLOCKED）：桌面被 Windows Terminal 等第三方窗口遮挡，computeruse 变更动作后恢复先前前台致四个验收控件不可目视（侧栏导航可证、应用存活）；高对比/多屏/混合 DPI/Win10/读屏/系统 DPI 仍 NOT_VERIFIED（环境限制）。

- 2026-12-26：P5 实机验收（computeruse 驱动、隔离 data-root、Win11/单显示器）驱动五轮 UI 缺陷修复与实机复验闭合：①Records/Quick 网格 SelectionUnit Cell→FullRow＋详情面板与 CurrentCell 联动，「编辑所选字段」启用态挂 CurrentCell DP 变化（Dispose 幂等解绑）；②四网格横滚 Auto＋星宽/Auto 列 MinWidth 按 CJK×24+16（200% 推导，12 列）钳制＋静态守护扩面（UiPhaseGuardContractTests 9 Fact）；③空场次态网格溢出不可达→新增 `EmptyGridScrollExtent`（空态且列合计>视口切像素滚动＋显式宽，出现行恢复逻辑滚动；Unwire 入口挂 Quick/Records Dispose）；④Records 详情展开工具栏 hint 收起（~490px 竖条根除）＋字段编辑保存后行选中/CurrentCell 保留（RestoreSelection 按 Id 重找）；⑤Training 页根 ScrollViewer 化＋MultiBinding 网格高（视口−ΣAuto−30−0.01、240 保底）解 150%+窄窗垂直不可达；三筛选下拉 DisplayMemberPath→ItemTemplate 解自定义模板下对象项裸 ToString。证据：.NET 10 Release 构建 0 错误、改动文件零新警告；Native.Tests 443/443；UiTests 277 通过＋3 硬件门控跳过=280、0 失败；五轮 implementer→tester→reviewer 反馈环全绿（零 Critical/Major）；实机 100% 行为全路径、150% 窄窗裁切/滚动/下拉/编辑保存往返、125%/200% 采样 PASS（高对比、多屏/混合 DPI、Win10、读屏、系统 DPI 125/200% 仍 NOT_VERIFIED 按环境限制）。待裁定残留：Catalog 省略单元格全文路径、DMP 下拉三消费方、导出按钮半裁、场次筛选选择框空白（record 等值 SetProperty no-op 机制）。
- 2026-12-25：完成 Native UI 已批准设计合同的落地批次（P0–P4）。①令牌纯度：`App.xaml` 新增字号/行高/会话输入高度令牌，163 处 `StaticResource FontSize*` 与高度令牌改 `DynamicResource`，XAML 内数字字号、数字圆角与字面量字体族清零（新增静态守护断言防回流）。②侧栏：7 个文字 glyph 改为跟随 `RadioButton.Foreground` 着色的单色矢量 `Path`，7 个 `…NavLabel` 可见文字保留。③字体缩放：新增 `Infrastructure/FontScaleService.cs`，按 Windows 文本缩放（`HKCU\Software\Microsoft\Accessibility\TextScaleFactor`）缩放字号与文本相关高度，100% 时取值与基准相同，`--render-ui` 预览渲染固定 100%。④多屏/混合 DPI：新增 `Infrastructure/WindowPlacement.cs`，用既有 `System.Windows.Forms.Screen` 工作区把 7 个窗口钳制在所在显示器工作区内（零新依赖、零新 Win32 互操作）。⑤训练数据页：`TrainingViewModel` 暴露真实 `IsLoading`/`HasError`，`TrainingPage` 增加 Loading 遮罩与 Error 横幅并保留 `training-page-status`。证据类别：CURRENT STATIC FACT 与自动化测试 PASS；真实桌面 DPI/多屏/IME/读屏/三主题视觉 NOT_VERIFIED（用户选择延后单独安排）。SDK 10.0.401 Release build 0 errors；`Native.Tests` 443/443、`UiTests` 273 通过 + 3 既有硬件门控跳过（PASS 716 / FAIL 0）；correctness review 两轮均 0 Critical/0 Major。
- 2026-12-25：修复高对比主题下强调色文字不可见：`AccentBrush` 与 `AccentSoftBrush` 在 HighContrast 分支同为 `HighlightBrush`，导致会话状态芯片（`Views/MainView.xaml:101`）与关于窗版本号（`Views/AboutWindow.xaml:32`）前景与背景同色；新增 `AccentOnSoftBrush` 令牌（浅/深=accent、HC=highlightText）并改这两处前景，`ThemeServiceTests` 调色板键列表同步补键。证据：三主题 48 张渲染裁图与像素统计（HC 芯片区白字 559 px、版本卡白字 279 px，浅/深同区像素与修复前一致）；全量 `Native.Tests` 443/443、`UiTests` 273 通过 + 3 既有硬件跳过。真实桌面高对比/IME/读屏/多屏仍 NOT_VERIFIED。

- 2026-12-05：完成 NAT-T020 本场记录分页/总数/最早定位：`RecordEntries/RecordTotal` 200/页、加载更多、跳到最早；COUNT+首页同一 SQLite 读快照；Submit pending 行合并；导出修复 5000 截断。301/5001/重启/切场/编辑/导出通过；RecordPagingUiTests 18/18、NativeStorePagingTests 8/8、Core 377/377。真实桌面滚动/虚拟化/DPI/读屏未验证；同场次 Select/Refresh 页应用乱序 Minor 记录待后续。
- 2026-12-05：关于窗口新增“木东科技 震撼人心”品牌行；About/QuickWindow/SessionPicker/SessionEditor/FieldEdit 使用品牌窗口图标（不再显示 .NET 默认图标）；源码版本 1.0.22。

- 2026-12-04：完成 NAT-T019 资料库状态可见性与坏库保护：资料库页显示 MiitStatus/CatalogSummary/LocationStatus，启动按钮忙碌态与取消按钮；取消后“正在取消…”在同步完成/OCE/异常/未发布各出口结算，finally 仅兜底；坏 QTH 库/缺表捕获保留旧树并显示错误；QTH 按钮明示“仅本地”刷新。SDK 10.0.401 Release build 0 errors/85 warnings；CatalogPublication 15/15、QthPackageService 4/4、全量 553/553。真实 WPF 按钮点击/网络取消未验证。

- 2026-12-04：加固 Native 旧库迁移备份安全：卷根逐组件目录句柄锚定、相对句柄创建/写入备份、创建后句柄最终路径校验、失败仅按原创建句柄删除；空 allowlist 预检改为零源 I/O 回执（BlockedUnsupportedPlatform、SourcePresence=NotChecked、schema/迁移版本/指纹/哈希/行数 NotRead），UI 明示“源存在性：未检查”。SDK 10.0.401 Release build 0 errors；LegacyPythonMigrationTests 45/45×3、LegacyMigrationSnapshotTests 8/8、Category!=Hardware 367/367、headless LegacyMigrationUiTests 1/1。allowlist 仍为空；真实桌面/生产迁移未验收。

- 2026-11-28：修复麦克风 PCM peak 在 `short.MinValue` 上调用 `Math.Abs(short)` 溢出的问题，先扩宽至 `int`；增加合成极值回归（min/0/max）。SDK 10.0.401，聚焦 UI 测试 3/3 通过，correctness review approve；未启用硬件测试。
- 2026-11-28：补强旧库迁移回归：同日同名且 external identity 冲突时拒绝导入，并断言合成旧库快照不变；SDK 10.0.401，`LegacyPythonMigrationTests` 32/32 通过。仅合成数据，未触生产库。
- 2026-11-28：修复麦克风硬件 UI 用例在当前 xUnit/VSTest runner 中动态 Skip 被误报为失败：改为授权条件 Skip，并保留用例内 WinMM 前守卫。SDK 10.0.401 Release build exit 0（33 warnings/0 errors）；非硬件 `QuickInputUiTests` 43/43通过，未授权枚举 1 skipped/0 failed/exit 0。真实麦克风与远端 Actions 仍 NOT_RUN。
- 2026-11-22：关于页删除“Windows 原生版 · 快速、离线、键盘优先”副标题；版本、更新渠道和数据位置等内容保留。UI 测试与隔离视觉树断言通过。
- 2026-11-21：修复主界面正文字重偏细：`MainWindow.xaml:14` 根节点继承 `FontWeight="SemiBold"`，使普通导航、字段标签、表头与状态文字和已选导航项一致；本机 Microsoft YaHei UI 仅有 Regular/Bold/Light，`Medium` 会落回 Regular，故改用 `SemiBold`。SDK 10.0.401 Release `--no-restore` 构建 exit 0（0 errors/24 warnings）；隔离实例截图确认主要区域文字变粗且无明显截断。完整 DPI/主题/读屏矩阵未验证。
- 2026-11-14：Excel导出固定场次快照并使用净化后的单文件名和所选目录；先生成临时工作簿，再提交目标。仅经用户明确确认的既有目标才允许替换，确认授权的是该路径提交时的当前文件（非内容/文件ID CAS），确认提示警告此残余风险且默认 `MessageBoxResult.No`；未授权目标及竞争新建不覆盖、失败关闭。SDK 10.0.401 `--no-restore`：Native导出/E2E/VideoReplay窄测16/16、UI切场1/1、默认No改动后UI切场1/1（exit 0）；不代表完整UI验收。
- 2026-11-15：修复 Native 启动时静默隐藏旧库迁移 marker 结果：completed/skipped marker 均可见；skipped 明确提示旧库未导入且该 marker 不能证明迁移完成；无旧库仍显示普通就绪状态，本地会话可用。使用临时 SQLite、禁网、测试全局状态序列化/恢复的隔离 ViewModel 测试 `CatalogPublicationViewModelTests` 11 passed/0 failed/0 skipped；.NET SDK 10.0.401 Release solution build exit 0（0 warnings/0 errors）；correctness review approve（0 Critical/0 Major）。真实桌面 UI 未验证（仅隔离 ViewModel 测试），不代表生产迁移验收。

### 文档

- 2026-12-27：发布 v1.0.25：新增 `release-notes/v1.0.25.md` 发布公告；版本号 1.0.24→1.0.25（`HamCheckin.Native.App.csproj`、`installer/ham-checkin.iss` AppVersion/VersionInfoVersion、README 头部与「下载与安装」「应用更新」、`installer/README.md`）；同步隐私协议 v2 与匿名使用统计文档（README、`docs/USER-MANUAL.md` §15/§16、`docs/DECISIONS.md` DEC-016、`server/cloudflare/README.md` 已部署状态与端点说明）；Worker 已执行 `npx wrangler d1 migrations apply hamtrain --remote`（`0002_usage.sql`）与 `npx wrangler deploy`，线上实测 `/v1/health` 200、`POST /v1/usage:ping` 200、非法入参 422、`GET /v1/admin/usage` 无令牌 401、非 POST 405。

- 2026-12-27：发布 v1.0.24：新增 `release-notes/v1.0.24.md` 发布公告；版本号 1.0.23→1.0.24（`HamCheckin.Native.App.csproj`、`installer/ham-checkin.iss` AppVersion/VersionInfoVersion、README 头部与「下载与安装」「应用更新」、`installer/README.md`）。

- 2026-12-27：发布 v1.0.23：新增 `release-notes/v1.0.23.md` 发布公告；README 版本号与「下载与安装」「应用更新」章节更新为 1.0.23（安装包仍指引 v1.0.22，本版未随附 `HAM-Setup.exe`）；`installer/README.md` 的 AppVersion 同步为 1.0.23。

- 2026-12-25：更正 `docs/UI_DESIGN_SPEC.md` 与 `docs/UI_INFORMATION_ARCHITECTURE.md` 的滞后表述：三主题机制标为「已存在（静态事实，实机 NOT_VERIFIED）」、侧栏入口改为七项并把「连接手机（LAN）」「训练数据」纳入 IA 表、作废旧「固定浅色」表述、更正引用行号。仅文档，未改产品行为，未运行产品测试。

- 2026-12-20：新增 `legal\` 许可目录（AAL 正文 `LICENSE.txt`、作者 GPG 清晰签名 `LICENSE.txt.asc`、验签公钥 `LICENSE-signing-pubkey.asc`、`THIRD-PARTY-NOTICES.md`）与 README／用户手册的「许可与署名」章节：下游可闭源、再分发源码须保留可验证的签名许可、再分发程序须随文档附签名并在每次启动显著署名。许可正文取自 SPDX `AAL.txt`，规范化比对与原文逐字一致，仅替换作者占位与版权年份 2002→2026；签名在全新临时 `GNUPGHOME` 仅导入公钥后验签为 `Good signature`，改一字则为 `BAD signature`。签名密钥 `AE1A 560D 8C5C 0609 27CA 9591 B33D 8481 694B C42A` 已于同日加口令保护，既有签名无需重签；私钥离线备份不在仓库内。

- 2026-12-05：重写根 README 为 Native 1.0.22 当前产品说明；新增 `docs/USER-MANUAL.md` 完整用户手册、`release-notes/v1.0.22.md` 发布公告与 `installer/README.md` 安装器说明；`native/docs/USER-GUIDE.md` 标注为 1.0.19 历史指南并指向新手册。

- 2026-11-20：记录 NAT-T022 获准隔离桌面验证：Windows 11 build 26300 x64 上指定 Release apphost 的用户可见主题变化及恢复已核验；合成草稿未提交，通知映射与其余桌面矩阵仍未验证。本次未构建、测试或发布。详情见[验收记录](native/docs/VERIFICATION.md)。
- 2026-11-15：ENG-018 阻塞状态记录：先前本地定向 `Test-Path`/`Get-Item`、`Get-ChildItem docs/audit -Recurse` 及隐藏 glob 检索均未发现被 `docs/audit/SOURCE_COVERAGE.md:127`、`docs/audit/ISSUE_INVENTORY.md:76` 引用的三个文件：`docs/audit/E/untracked-complete-6168.txt`（manifest）、`docs/audit/E/untracked-metadata-complete.json`（metadata）、`docs/audit/E/untracked-classification-complete-6168.csv`（classification）；`docs/audit/`仅见5份Markdown。该证据仅说明所列路径当前本机不存在，不推断其曾否生成/何时丢失或当前精确未跟踪数量。解除条件：恢复权威manifest/metadata/classification文件，或用户另行批准以新的只读方法重建清单；本次未重建或打开/哈希扫描资产。

- 2026-11-15：完成 NAT-T010 别名优先级窄验收：按源码确认用户/本地/内置/MIIT优先序，合成测试验证本地胜同名MIIT、user/default碰撞与disabled过滤、同键异canonical QTH不猜，预览UI验证显式QTH选择保持。使用 .NET SDK 10.0.401、`--no-restore`，先Core后UI串行运行；Core 5/5、UI 2/2 passed，均0 failed/0 skipped、exit 0。先前并行运行曾因共享Core输出目录报CS2012，归类为测试编排问题，串行重跑通过；未访问真实目录、网络或设备。
- 2026-11-15：将 LB-T03 场次身份标为阻塞：静态源码与既有合成测试显示同日同名冲突会拒绝整批而非静默合并，逐场次映射可记录source、旧/新ID、external字段与reason；但不同主控/external key的同日同名场次应独立导入还是审计归并，尚无批准规则。未运行测试或访问SQLite实例。解除条件：明确处理规则并以合成fixture核验不静默合并及旧→新ID/reason可追溯。
- 2026-11-15：将 LB-T07 旧源路径预检标为阻塞：静态检查显示可通过启动参数 `--data-root` 覆盖默认Root，设置页仅展示Native `DatabasePath`；迁移调用处按 `FoundLegacyDatabase` 分支显示状态。未见设置页目录选择、旧源指纹/计数/迁移版本展示或调用处明确的“源缺失”提示。此为静态调用链证据，不推断迁移器内部缺源处理；未运行代码/测试或访问SQLite。解除条件：明确非默认源路径选择、源/目标/迁移版本呈现、指纹/计数语义及缺源提示流程，再以隔离合成目录验证。
- 2026-11-15：将 NAT-T018 动作/设置持久化标为阻塞：静态检查未证实快捷键绑定有独立Native配置持久化/重启加载；部分默认绑定未接入动作分发，Win modifier不能由设置UI录入，冲突校验/状态可见性有缺口（证据：`MainViewModel.cs:65-99,540-594`、`MainView.xaml.cs:287-318,751-767,1038-1056`、`ShortcutGesture.cs:38-53`、`GlobalHotkeyService.cs:20-47,74-81`、`MainView.xaml:245`）。TODO要求记录级撤销语义先确认，但当前没有批准规则。未运行代码/测试，未接触用户配置或生产数据库。解除条件：明确撤销范围/确认流程，完成持久化及快捷动作/Win/冲突可见行为，再用隔离配置和合成UI测试验证。
- 2026-11-15：将 LB-T09 有限兼容金标准标为阻塞：本地Python测试对呼号、歧义QTH、设备别名和unmatched有候选断言，但未绑定经认可的0.9.4源码提交/hash或用户批准范围；signal/power冲突及旧时间文本覆盖没有golden。不得由旧实现臆造expected；未运行Python或访问历史数据库。解除条件：取得可绑定且获批准的golden矩阵，补齐缺项后以纯合成fixture验证。
- 2026-11-15：将 ENG-005 供应/复现策略标为阻塞：本地依赖定义及CI/Release含范围或浮动版本，Native未启用锁定模式，检查范围未见依赖漏洞扫描步骤或含时间/来源/版本的扫描记录；可变Action tag与SDK选择也未锁定。版本号及EXE SHA256不是漏洞扫描证据，离线未知不代表无漏洞。未联网或运行安装、restore、构建、扫描。解除条件：批准依赖来源/锁定策略，并取得获授权扫描工具/数据源后验证图漂移失败并记录扫描元数据。
- 2026-11-15：将 MEDIA-TODO-03 历史构建绑定标为阻塞：现有跟踪 triage 记录目录无经校验的程序集/源码 commit/发布清单映射，录制构建未确定；无法绑定时需用户确认仅作历史交互参考，而已检文档中无该确认。此为已跟踪文本记录，不是对原片的重新检查；未读取/散列/播放原片，未做声音或语义审查。解除条件：提供可追溯构建链，或明确仅历史参考决定；拟报当前缺陷另须当前构建独立复现。
- 2026-11-15：完成 LB-T10 工具/Gate/附件文档收尾：记录 Python legacy 与 Native .NET 10 CI/Release 配置分层、Native App 自包含 EXE 来源及兼容副本同字节/SHA-256 代码合同。依据 workflow、release.py 与既有测试源码静态核验；本次未运行构建、测试、CI 或 Release，远端 Actions/Release 未验收。
- 2026-11-15：完成 LB-T08 旧资料依赖/画像文档盘点：记录旧库位置、CatalogLoader 只读别名字段/筛选及缺库/读取错误影响，以及 LegacyProfileReader 按呼号读取最多 300 条未删除签到并由 ProfileAggregator 聚合；源码/测试文本搜索未发现直接调用点，实际用户入口未知。此项仅为静态源码证据，不表示完整历史 schema 或生产库验收；仅改文档/TODO，未访问 SQLite 实例或运行构建/测试。
- 2026-11-15：完成 NAT-T025 文档事实边界收尾：README、Native README 与验证记录区分源码 `1.0.20` 和 `1.0.19-r29` 历史候选，修正仍以现在时描述 `1.0.19` 的文案，并注明没有当前 `1.0.20` 产物动态验收证据；TODO 中 NAT-T025 保持开放。仅改获准的五份文档；相对链接/锚点和 `git diff --check` 核验通过；未运行构建、测试、当前 EXE 动态验收、联网或发布。

- 2026-11-15：LB-T01 文档收尾：README 明确现行 Native 与 Python 0.9.4 历史兼容/维护工具边界，并将 365dt 历史同步标为非 Native；`RELEASE_GATE.md` 标注为 2026-08-23 的 Python 0.9.4 历史快照，旧 PASS/测试数不代表 Native C# 或当前 GitHub Actions 状态。未删历史资料，未改源码/workflow，未运行构建、测试或发布。

- 2026-11-15：完成 LB-T06 别名优先级文档同步：CatalogLoader 只读取 `enabled=1` 项，以归一化键写入既有字典，非 user 项先、user 项后，组内按 priority/id 升序并由后项覆盖。合成 `uv-5r`/`uv5r` 碰撞验证 user 值覆盖 default、较高 user priority 胜出、disabled 行忽略。SDK 10.0.401 Release solution build exit 0（43 warnings/0 errors），CatalogLoaderTests 16/16 passed/0 failed/0 skipped。本次仅同步 TODO/CHANGELOG，未重跑构建或测试；其他目录、同步及真实数据验收仍开放。

- 2026-11-15：新增 Native 旧 Python SQLite 兼容说明，并同步架构、用户指南与 Native README。按当前 `LegacyPythonMigration` 白名单记录 `sessions/checkins` 的保留、默认、跳过、只读依赖和不迁移项；标明受限 v1–v10 版本/身份契约及未核实历史 schema。既有本机合成 SQLite 运行记录 4 passed/0 failed/0 skipped、源/备份逐值一致；不代表真实生产迁移或全历史格式已验收。本次仅文档收尾，未改代码、未重跑构建或测试。

- 2026-11-14：本地工作区新增 `AGENTS.md`、`docs/PROJECT_CONTEXT.md`、`TODO.md`、`docs/DECISIONS.md` 与 `docs/ISSUE_INVENTORY.md`，建立长期协作规则、项目事实、完整任务、决策及问题入口，并链接Phase0审计证据。上述文件仍为未跟踪文件，不纳入本次Native代码推送；仅文档维护，未修复产品行为或运行产品构建/测试。
- 2026-11-14：本地工作区新增 `docs/UI_INFORMATION_ARCHITECTURE.md` 与 `docs/UI_DESIGN_SPEC.md` 两份Phase2候选设计，并将 PLAN-P2-IA / PLAN-P2-DESIGN 标记为 Blocked 等待用户决定七项设计选择。相关文档和任务记录仍未跟踪，不纳入本次Native代码推送；未改产品行为或运行产品构建/测试。
- 2026-11-14：用户已确认 Phase2 UI 设计方向（七项均选 A），IA / 设计规范与任务记录已在本地工作区更新；相关文件仍未跟踪，不纳入本次Native代码推送。未改运行代码/产品行为，未运行构建/测试。
- 2026-11-14：本地工作区同步用户继续完成全项目目标的授权边界，校正Phase2文档任务状态与依赖，明确LB-T02/T08作为PLAN-P3-DATA前置，并保留旧字段迁移 / ProfileReader等实施事项为开放。相关文档/TODO/决策文件仍未跟踪，不纳入本次Native代码推送；未改产品行为。构建、测试、网络、生产数据、桌面/外设及发布均 NOT_RUN。
- 2026-11-14：授权边界补充：六份指定文档明确 Git commit 与 Git push 不属于本目标授权且各自须单独授权；TODO 依赖 / 状态只读核验通过。仅文档维护；未改产品行为，未运行产品构建或测试。
- 2026-11-15：完成 ENG-002 本机SDK与离线资产核验：使用 `%USERPROFILE%\.codex\dotnet10\dotnet.exe`（SDK 10.0.401）及本地 NuGet 缓存唯一源，Native solution `win-x64` restore exit 0；五项目 assets 均匹配 `net10.0` / `net10.0-windows` 和 `win-x64`。release workflow声明 `10.0.x`，普通PR Native gate仍开放（ENG-001）；未运行构建或测试。仅更新任务/证据记录，未改产品行为。
- 2026-11-15：澄清根README与Native README的C#现行产品/Python历史工具边界、Native工程版本来源、SDK和自包含目标；校正release tag版本来源、release.py省略参数的历史默认版本、Native测试过滤范围与PR gate缺口。仅文档更新；未改工具/工作流/产品行为，未运行发布、构建或测试。
- 2026-11-15：完成 ENG-001 Native PR Gate 文档同步：普通 PR 与 main push 配置独立 Windows/.NET 10 Native job，原 Python 3.11/3.12 matrix 保留；Native job restore/build，按 `Category!=Hardware` 测试并上传 TRX 与运行元数据。离线本机证据：SDK 10.0.401 Release solution build exit 0（0 warnings/0 errors）、Native Core tests 207/207、合成编译错误和断言错误注入均触发预期失败。远端 GitHub Actions 未运行，本条不表示远端 CI 已执行。本次仅文档同步，未运行构建或测试。
- 2026-11-15：ENG-014 的 Native 硬件测试分层与门禁代码已实现：硬件用例按 `Category=Hardware` 分类并要求显式授权、无设备时Skip；PR Native job 排除该类测试，配置20分钟job/2分钟hang timeout，并在always条件下上传TRX与dirty/SDK/OS/filter等元数据。SDK 10.0.401 Release solution build exit 0（0 warnings/0 errors）；临时xUnit过滤器的安全/Hardware分类选择各1/1通过；合成编译/断言故障日志显示相应失败。复审 approve（0 Critical/0 Major，1 Minor：麦克风枚举超时不取消原生枚举，可能遗留延迟异常）。真实设备/桌面与远端GitHub Actions未运行；TODO ENG-014保持In Progress，不代表完整现场验收。
- 2026-11-15：完成 NAT-T009 资料快照发布实现验收：每次reload以新内置基础层和指定外部root overlay重建，generation排序阻止旧结果覆盖新快照；load失败/取消保留当前快照并保持报告一致，发布后当前草稿立即重解析且QTH刷新失败/取消不抑制新解析；InputParser/CatalogSnapshot热路径不调用磁盘、SQLite、网络或Loader。SDK 10.0.401 Release solution build exit 0（14 warnings/0 errors）；CatalogLoaderTests 15/15、CatalogPublicationViewModelTests 7/7 passed（均0 failed/0 skipped）；correctness review无Critical/Major。仅覆盖NAT-T009；NAT-T010、LB-T06、PLAN-P3-CATALOG仍开放。真实桌面UI未验证。

## 1.0.19 (2026-10-06)

- 修复主窗口和快捷小窗在输入中间修改时覆盖后缀的问题；解析器、候选查询和后台任务不再写回用户原文，旧修订结果不会覆盖新草稿。
- 增加跨省市行政缩写的保守拆分：完整缩写优先，带省码的未知尾缀保留待修正；`BH8`、呼号和带数字型号不再误判为地点。
- 按视频现场样例加入 `7900`、`jsycxs`、`bh8`、`山东qcd`、`广东省汕头市m507` 回归测试，并保留未知尾缀而不是擅自猜测。
- 录屏改为只录制 HAM 点名助手软件客户区，禁止回退桌面/显示器；麦克风默认关闭，输出固定为 MP4。
- 每次启动在后台检查更新；继续使用既有 GitHub Release、`main/updates/latest.json` 和 SHA-256 校验渠道。
- 更新关于页、开发者信息和版本说明；开发者为 `BA4THG（HX-Wrdzgzs）`。

## 1.0.17 (2026-10-06)

- 将“不完整呼号不应被识别为 QTH”的保护下沉到地点目录服务，字段编辑器和其他地点查询入口也不会把 `BH8` 误判为北海。
- 修复输入法/Unicode 文本事件先到而组合结束通知缺失时解析卡不刷新的问题；原文仍由用户输入控制，预览现在按最新修订号更新。
- 修复发布版隔离启动仍读取用户资料库的问题，测试和 `--data-root` 现在使用同一份隔离地点/设备快照；`BFUV5R` 在发布 EXE 中恢复为 `宝峰 UV-5R`。
- 为快速录入解析卡增加稳定的 UI 自动化标识，并把视频中的 `7900`、`jsycxs`、`BH8` 回放样例接入发布 EXE 黑盒检查。
- 版本、关于页、设置页、文件版本和程序集版本统一为 `1.0.17`。

## 1.0.16 (2026-10-06)

- 修复窄窗口顶部场次操作区挤压到右侧的问题：窗口宽度较小时自动换到场次标题下方，按钮仍在客户区内可见、可操作。
- 收敛页面过渡和成功提示动画，启动首屏不再因动画产生闪烁；输入文字、焦点、光标和解析结果不受动画影响。
- 在设置页明确显示“每次启动后自动检查更新；联网失败不影响录入”，并保持现有 GitHub Release、稳定清单和 SHA-256 更新渠道不变。
- 版本、关于页、设置页、文件版本和程序集版本统一为 `1.0.16`。

## 1.0.15 (2026-10-06)

- 修复全国同名中文地点在快速录入中被启发式规则误选的问题，改为显示候选并要求确认。
- 归一化“省、市、市”重复行政层级，避免临夏市、楚雄市等地点出现重复城市名。
- 修复短设备查询把 `k1` 误推荐为 `TK11` 的建议污染问题。
- 新增全国目录唯一缩写、同名地点和录屏样例审计；版本、关于页和自包含发布包统一为 `1.0.15`。

## 1.0.14 (2026-10-06)

- 按三份实际点名表共 129 条记录做只读重放，修复 `GM338` 品牌丢到未识别、`TK11` 被错误吸附为 `UV-K1`、`即时通 D900` 被吸附为 `D9000` 等确定性识别问题。
- 补入现场设备别名 `GM338`、`TK11`、`KT-118`、`D900`、`AR-152`、`威诺-N76`、`威派克斯 2108`，并补入 `1.2米玻璃钢` 天线写法。
- 收紧设备候选搜索：未知型号不再因为包含短别名而被误报成其他设备；仍保留足够长前缀的候选提示，并要求用户确认。
- 三份实际表格重放结果：129 / 129 行的 QTH、设备、非空天线和功率均与规范化期望一致，未产生剩余差异。
- 版本、关于页、设置页、文件版本和程序集版本统一为 `1.0.14`。

## 1.0.13 (2026-10-06)

- 修复后台资料库重新解析覆盖用户已确认 QTH 候选的问题：同一条草稿在相同修订号下会保留用户明确选择的地点，原始输入不改写。
- 资料库更新和断点续传统一使用当前配置的数据目录，隔离测试和生产目录不会串读。
- 根据旧版点名表和公开行政归属补入四个高置信度地点：丰台南路、盐仓桥、凤台路、安徽乌江；未确认的境外或歧义地点仍保留原文。
- 新增 WPF 黑盒回归，覆盖“选择 `bj` → 后台重新解析 → 仍保持北京市”的现场边界、输入编辑/页面切换动画稳定性和顶部场次按钮窄窗口边界；UI 测试更新为 29/29。
- 版本、关于页、设置页、文件版本和程序集版本统一为 `1.0.13`。

## 1.0.12 (2026-10-06)

- 修复双窗口输入竞态：非活动输入框携带旧修订号的延迟通知不再覆盖当前获得焦点的草稿。
- 新增白盒回归，验证活动编辑器仍可接受旧基准上的真实 IME/文本修改；WPF 黑盒测试更新为 26/26。
- 核心测试更新为 164/164；版本、关于页、设置页和程序集版本统一为 `1.0.12`。

## 1.0.11 (2026-10-06)

- r10 扩展全国行政区组合缩写：增加海南 `hnhk`、陕西 `sxxa`、内蒙古 `nmhhht`、黑龙江 `hlheb` 等常见省码变体，仍只生成“省码+城市/区县码”的组合，不把短省码单独强行映射。
- 对 `hnzz` 这类跨省同码保留互斥候选（河南郑州 / 湖南株洲），要求用户明确选择，避免提高覆盖率时引入错误 QTH。
- 版本、关于页、设置页、文件版本和程序集版本统一为 `1.0.11`；本地候选包和效果图重新构建并完成隔离启动验证。

## 1.0.10 (2026-10-06)

- r9 修复快捷小窗最小尺寸布局：窗口缩到 `420×190` 时自动收起最近记录，保留场次、输入框、解析字段、提交按钮和状态栏；恢复高度后最近记录自动显示。新增 WPF 最小窗口黑盒回归，完整 UI 测试升至 25/25。
- r8 本地候选完成录屏逐帧问题回放：补入 `ba4scr bfuv36 扬州邗江 7900`、`ba4vnn jsycxs bfuv5r yz 高`、`zs7900` 字段编辑和 `bh8` 不误判 QTH 的黑盒金标准；158/158 核心、24/24 WPF UI、隔离启动、10 张 WPF 效果图、Open XML 和隔离 Microsoft Excel 只读打开验证通过。旧版 Excel `sheet1.xml` 修复提示仍保留为历史证据，不把旧文件冒充为新版导出结果。
- r7 本地候选继续修正快捷小窗布局：显示最近 3 条记录、场次元数据和下一序号，保留输入框焦点，不让记录区抢键盘输入；通过 157/157 核心、24/24 WPF UI、隔离启动和 10 张真实 WPF 效果图验证。
- 修复全国行政区缩写的歧义决策：`bj` 等同码多地点不再按行政层级强行猜测，改为显示候选并要求明确选择；选择后只改变 QTH 标准值，不回写或覆盖快捷输入原文。新增核心与 WPF UI 回归，r5 候选包通过 157/157 核心、22/22 UI 测试。
- 启动输入链路继续解耦：SQLite/场次初始化移到后台，界面显示后即可先输入草稿；提交仍等待本地场次准备完成，初始化完成后不清除用户已经输入的原文。r6 候选包通过 157/157 核心、23/23 UI 测试。
- 地点库页面改为显示全国省/市行政区树：没有详细地点包的省市也会显示“未下载”，并把 `qth_places.db` / `qth_admin.db` 的已安装数量合并到对应节点；不再让空树误导用户以为本地库只有少数省份。
- 增加全国唯一行政区 ASCII 缩写扫描回归，并补录 2026-10-04 视频中的 `jsjr shks8600 yz 高` 组合；快捷输入仍保留原文，不用解析结果回写覆盖后缀。

- 输入编辑事件新增“强制应用”边界：焦点中的主窗口或快捷小窗只接受用户自己的完整原文；IME 组合状态和跨窗口通知不能再整段回写覆盖前后缀，只有成功提交清空、场次切换等明确程序操作可以替换文本。
- 提交请求现在捕获提交时的场次和修订号；提交等待期间切换场次，不会把旧场次的完成回调写进新场次的列表或下一序号。未知设备型号仍不自动猜品牌，但设备编辑器会从本地资料快照提供相近型号候选，必须由用户确认。
- 清理录屏页底部重复的小标题，并把尚未上传 GitHub Release 的 1.0.10 界面文案改为“本地候选版”，避免把本地候选包误认为稳定发布。
- 修复已结束场次仍能看到可编辑快速输入和字段编辑入口的问题：结束场次现在从输入框、提交按钮、表格字段入口到字段写入服务全部只读。
- 根据 2026-10-04 录屏补充 `KT-8900D` 现场设备别名；对 `山东qcd` 这类省份明确但城市缩写未收录的写法保留 QTH 原文，不擅自猜测城市，也不把它丢到设备列。
- 启动更新检查提前到每次真实初始化开始时异步启动，继续使用 GitHub API → 稳定清单回退，不阻塞 SQLite、资料库或首个字符输入；新增两次隔离初始化黑盒回归。
- 全国行政区短码回归扩展到浙江、广东、湖南、四川、云南、新疆、山东等省份的区县级写法，并明确拒绝缺少城市码的歧义短码。
- 新候选版本为 Native 1.0.10；更新仓库、稳定清单、测试标签和 SHA-256 校验协议不变。本地候选包重新构建后再进行隔离启动与哈希验证。

## 1.0.9 (2026-10-05)

- 将 2026-10-04 录屏中实际出现的 `ft-400xd` 规范化为八重洲官方型号 `八重洲 FTM-400XD`，同时保留未知 `pd660pro` 原文，避免无证据猜测品牌。
- 把 `ba4sim`、`bi4xfo`、`bh4syc`、`bi7ehj`、`ba4ufc`、`bg7oai`、`bh4gbn` 等录屏/隔离生产副本样例加入完整回放、SQLite 重启和 Excel 导出回归。
- 录屏安全修复：只采集 HAM 点名助手窗口客户区，禁止失败时回退到整屏；输出先写同目录临时 MP4，成功封装后才落到用户文件名；已有 MP4 不覆盖，失败临时文件清理；并发停止请求共享同一收尾任务。
- 扩充跨窗口输入与现场识别证据；本地候选版本升级为 1.0.9，更新渠道、仓库和 SHA-256 校验约定不变。

## 1.0.8 (2026-10-05)

- 根据生产数据库 92 条记录重新审计识别结果，补充跨省行政区缩写、设备别名、天线型号和功率词典。
- 修正 `湖南长沙`、`nj师范大学仙林校区`、`jsycxs` 等 QTH 解析边界，并保持全国行政区离线快照。
- 修正上下文天线识别：`NR770`、`X300`、`XZ50`、`SGM507`、`ZS7900` 等型号在明确现场语境下不再进入未识别。
- 保持快捷输入中间修改、主窗口/快速小窗同步、IME 组合态和提交竞态保护。
- 版本号更新为 1.0.8；本地候选包和效果图将在本轮构建后重新生成。

## 1.0.7 (2026-10-05)

- 新增“中文省份 + 城市拼音”识别，例如 `山东qd`、`安徽mas`、`湖南cs`，并继续支持全国省、市、区县短码。
- 修复真实点名数据中的 `南京师范大学仙林校区` 被通用城市前缀规则截断的问题，完整地标优先匹配。
- 将真实录入中的 `jscz`、`jsha`、`jsxz`、`jssq`、`szzjg`、`shbs` 等缩写加入回归金标准。
- 重新执行 Native 核心、WPF UI、视频回放和 Release 构建验证；本地候选包升级为 1.0.7。

## 1.0.6 (2026-10-05)

- 修复主窗口与快捷小窗在编辑输入前部或中部时覆盖后缀的问题；焦点中的 TextBox 原文、光标和撤销栈保持为权威状态。
- 修复输入法组合态触发旧解析结果回写的风险；解析预览只读展示，不改写正在输入的原文。
- 增加跨省行政区常用缩写与设备型号/QTH 粘连识别，避免 `bh8`、`sgm507` 被误猜成地点。
- 将全国 2,521 条省、市、区县行政区快照压缩嵌入原生包；外部地点库仍在后台更新，启动早期也支持按省份组合的城市短码。
- 取消逐字解析动画，页面过渡和提交反馈改为短时轻量动画，改善现场输入响应。
- 窄窗口导航按钮改为自适应内边距，顶部场次操作区允许随窗口高度换行。
- 进入可录入状态后后台检查稳定更新渠道；启动检查失败不影响点名。

## 1.0.5 (2026-10-03)

### 发布链路修复

- 修复 Release 工作流同步稳定和兼容更新清单时，工作区已有 `updates/latest.json` 导致普通 checkout 被拒绝、随后推送非 fast-forward 的问题。
- 发布清单切换分支时使用明确的强制 checkout；只作用于 GitHub Actions 的临时工作区，不影响用户数据。
- 版本号、关于页、设置页、文件版本和程序集版本统一更新为 `1.0.5`。

## 1.0.4 (2026-10-03)

### 发布环境修复

- 针对托管 GitHub Actions 没有稳定交互式桌面和音频设备的问题，CI 中明确跳过依赖真实桌面/媒体设备的录屏和麦克风测试，避免环境限制误判为产品代码失败。
- 本地 Windows UI 测试仍保留真实窗口录制、MP4 封装和麦克风测试；托管 CI 只过滤无法在无交互桌面环境中可靠执行的媒体测试。
- 版本号、关于页、设置页、文件版本和程序集版本统一更新为 `1.0.4`。

## 1.0.3 (2026-10-03)

### 发布验证修复

- 修复 GitHub Release 工作流没有启用 WPF UI 测试隔离环境的问题，避免 UI 测试启动真实初始化流程后卡住发布任务。
- 发布前继续执行原生核心测试和 WPF UI 测试，版本号、关于页、设置页、文件版本和程序集版本统一更新为 `1.0.3`。
- 继续使用现有 GitHub Release、`main/updates/latest.json` 和 SHA-256 校验更新渠道。

## 1.0.2 (2026-10-03)

### 重新发布与版本信息

- 原生版版本号更新为 `1.0.2`，用于重新发布本轮 Windows Native 稳定版改动。
- 继续使用现有 GitHub Release、`main/updates/latest.json` 和 SHA-256 校验更新渠道。
- 关于页、设置页、文件版本和程序集版本统一显示 `1.0.2`。
- Release 工作流改为优先使用仓库内的中文版本说明，避免发布页只显示自动生成的英文摘要。

### 已包含的 Native 1.0.1 改进

- 快速点名启动后输入框保持为空，删除示例输入、历史建议条和“套用所选”按钮。
- 删除快速解析、录屏页面和设置页面中不必要的说明性小字。
- 新增设置页和关于页的“赞助开发”入口。
- 修复重复启动实例退出时释放未拥有 Mutex 可能导致的异常。

## 1.0.1 (2026-10-03)

### 界面与现场输入

- 删除快速点名页面的示例输入、历史建议条和“套用所选”按钮，启动后输入框保持为空。
- 删除当前解析、录屏页面和设置页面中不必要的说明性小字，保留实际操作控件和数据状态。
- 移除没有界面承载的“接受当前建议 / Tab”快捷键，避免出现不可见功能入口。
- 保留快速录入、QTH/设备/天线/功率解析、本场记录、字段编辑、快速小窗和后台任务功能。

### 版本、支持与稳定性

- 原生版版本号更新为 `1.0.1`，继续使用 GitHub Release、`main/updates/latest.json` 和 SHA-256 校验更新渠道。
- 设置页和关于页提供“赞助开发”入口；赞助完全自愿，不影响软件功能、数据和更新权限。
- 修复重复启动实例退出时释放未拥有 Mutex 可能导致的异常。
- 继续使用 C# / .NET 10 / WPF / SQLite，自包含 `win-x64` 单文件发布。

## 1.0.0 (2026-09-26)

### Windows 原生稳定版

- 发布 C# / .NET 10 / WPF / SQLite Windows 原生版，快速录入不依赖 Python、Qt 或 Excel COM。
- 修复快捷输入框修改前部或中部时覆盖后半段内容的问题；主窗口与快速小窗共用修订号草稿服务。
- 设备、QTH、天线和功率统一使用本地规范化规则；补充 `mtm8268`、`ct1300`、`shks8600`、`bfuv5r`、`4单元八木` 等视频现场写法。
- 字段编辑按单元格隔离，修改 QTH 不会连带修改设备、天线和功率；未识别原文继续保存在 SQLite 和审计记录中。
- Excel 导出改用 Open XML SDK，固定九列表头，不创建“未识别”列，并写入场次名称、日期、主控和中继。
- 用户数据固定写入 `%LOCALAPPDATA%\\HAM点名助手`；首次运行 Native 1.0.0 会把旧 Python 数据库只读复制、备份后导入 Native 库，旧库原文件不删除。

## Unreleased

### 关于、版本与支持

- 新增“关于 / 版本”窗口，显示本地当前版本与公开 GitHub Release 的云端最新版本；设置页可直接打开。
- 可以在软件内查看 Release 正文、发布日期，或直接打开对应 GitHub 更新页。
- 增加 GitHub 项目地址和自愿赞助入口；明确软件持续免费，不因赞助改变功能或更新权限。
- GitHub API 暂时不可用时，版本页面仍会尝试读取公开备用清单；失败只提示查询失败，不影响本地点名和 Excel。
- 暂不写入未确定的独立官网地址，当前以 GitHub 项目仓库作为官方发布地址。
- 发布脚本支持 `HX-HAM-X.Y.Z` 测试标签；测试版与稳定自动更新清单隔离。
- 测试构建会把完整的 `HX-HAM-X.Y.Z` 写入单文件 EXE；测试版只查询同名 GitHub
  Release，不会把稳定版 `v0.9.4` 错当成云端版本。

### 设备识别补充

- 根据用户提供的 2026-08-28 点名表补充现场设备别名：摩托罗拉 `M8268`、`M8668`、
  `P8260`、`R7`，森海克斯 `SHK-8800`，`TM-481`、`TM-8118`、`HYT-TM800`，
  泉盛 `UV-K6`、`UV-K1(8)`，以及 `FT-1907R`、`FT-5DR` 等写法。
- 设备别名与工信部本地型号库保持独立；未核准、旧型号或进口二手机仍可依靠用户词典
  和历史观察缩写识别，不会因为查不到工信部记录而丢到 QTH 或删除。
- 导入旧表时，如果本地别名和工信部缓存给出同一规范设备，补全预览优先保留工信部
  记录编号和同步批次，便于追溯来源。
- 筛选规则升级为 `radio-v2`，扩充工信部官方名称兼容：`调频手台`、`调频手持机`、`调频基站`、`数字对讲系统基站`、
  `短波单边带单台` 和 `调频电台` 等历史名称不会再落入未分类；为未核准的摩托罗拉
  `R6` 增加稳定现场缩写，输入 `r6` 可直接得到“摩托罗拉 R6”。

### 工信部同步可靠性

- 工信部请求改为复用同一 HTTP 会话，避免全量扫描期间混用不同服务节点的分页快照。
- 发现异常大页与前后唯一 ID 重叠或总数大幅不一致时，自动回退到官网原生 5 条分页拼回该页；
  同页重复、唯一 ID 数量不足和 SQLite 校验失败仍会拒绝原子换库。
- 理论末页后的补扫按唯一官网 ID 计数，能够覆盖官网实时插入/删除造成的页码位移；补扫达到
  安全上限仍保持上一份正式型号库不变。

### QTH 地点与性能

- 增加独立的本地 QTH 地点库，支持道路、学校、车站和地标的 `name → 省/市/区 → 完整 QTH` 映射；同名地点不会静默猜选。
- 支持 `njxw`、`njgl中山路169号` 等行政区缩写和地址尾部组合，提交时补齐为完整行政层级，同时保留原始输入。
- 地点包支持 JSON/JSONL/CSV/GZip/ZIP；导入放到后台，用户确认过的道路/门牌/地标会写入本地学习索引。
- 增加 QTH 后台同步：启动后可在空闲时校准内置行政区；可选配置 HTTPS 地点包和用户自己的天地图 Key，远程失败保留旧库，快速点名始终只查本地 SQLite。
- 天地图缓存范围限制为本地历史中已经出现的道路/学校/车站等 QTH，并提供同步间隔、在线缓存上限、手动同步和取消入口，不在输入热路径联网或批量抓取全国 POI。
- 正常启动场次改为优先本地“第 1 场点名”，不再自动回到上次关闭时停留的场次；顶部“选择场次”仍可手动切换。
- 地点索引改为增量更新，避免每次确认一条道路都重建整库全文索引。
- 快速点名路径改为只写 SQLite，不在启动或每条快速录入时连接/读取/写入 Excel；Excel 改为场后导出或显式补同步。
- 启动历史同步移动到崩溃恢复和场次初始化之后；遇到后台任务竞态时自动稍后重试，不静默跳过。

## HX-HAM-0.0.2 (2026-08-24，测试版)

- 修复测试版下载后仍显示 `0.9.4` 的问题，EXE 内置版本改为 `HX-HAM-0.0.2`。
- 更新检查改为查询 `HX-HAM-0.0.2` 精确 tag，关于页面显示测试 Release 的完整标签和说明。
- 测试版仍使用真实 Release 附件和 SHA256 校验；不会改变稳定版用户的自动更新通道。

## 0.9.4 (2026-08-22)

本版本重点改进现场识别准确率、未识别数据保留、快速点名操作、自动更新发布链路，以及运行数据和安装目录兼容性。

### 识别能力改进

- 增加中文设备型号识别：
  - 八重洲150R
  - 海能达pdc580
  - 海能达pdc690
  - 好易通800
- 增加现场常见天线识别：
  - 八木
  - 老鹰507
  - x520
  - 770s
- 改进中文品牌+数字型号的识别规则，避免设备型号被错误放入 QTH。
- 设备缩写分为两条来源：工信部本地电台型号库从官方型号生成完整/后缀缩写；
  未核准、旧型号和进口二手机型则从已经明确保存的“原始设备→标准设备”记录学习历史缩写。
- 支持“品牌 + 未核准型号”首次明确录入，例如“摩托罗拉 M8268”；后续输入 `m8268`
  可显示并使用“历史缩写”候选。一个缩写若对应多个品牌或标准值，不再自动猜测。
- 工信部型号补全支持连字符、空格和后缀写法，例如 `UV-K5` / `uvk5` / `k5`；
  多个官方型号共用短缩写时保留候选，避免误选。
- 改进未知设备和天线的字段保留逻辑，无法完全标准化时仍保留原始输入，不再直接丢失。
- 保留并回归验证 `qyt6900`、重复 `yz` 等已有现场输入规则。

### 未识别数据修复

- 手工将“未识别”内容修改为 QTH、设备或天线后，会自动从“未识别”列移除对应内容。
- 支持消费由多个 token 组成的设备型号，例如“海能达 pdc580”。
- 重复出现的相同未识别内容只移除一次，避免误删其他人工记录。
- SQLite 和 Excel 后台同步会同时更新标准字段和“未识别”字段，避免两边出现重复数据。

### 数据目录与安装兼容性

- 配置文件、SQLite 数据库、日志和备份默认迁移到：

  `%LOCALAPPDATA%\HAM点名助手\`

- 软件不再依赖 EXE 所在目录或快捷方式的当前工作目录。
- 软件移动到其他磁盘、通过快捷方式启动或安装到其他目录时，数据位置保持不变。
- 导出本场和生成模板的默认保存位置改为用户“文档”目录。
- 首次升级时自动复制旧版 EXE 同目录中的运行数据。
- 迁移采用不覆盖策略，目标目录中已有文件不会被旧数据覆盖。
- 旧版运行目录暂时保留，便于用户确认数据完整后可以手工处理。
- 用户在配置中明确填写的绝对路径不会被程序强制搬动。

### 快速点名操作

- “设置 → 常规”新增“快速点名写入键”，支持 Enter、Space、Ctrl/Shift/Alt+Enter 与 F2～F12，保存后主窗口和悬浮窗即时生效。
- 默认仍使用 Enter，已有用户升级后操作习惯不变。
- Space 模式下，单独输入有效呼号后按空格即可写入并进入下一位，普通 Enter 不会误推进。
- 因完整记录本身依赖空格分隔字段，Space 模式保留 `Shift+Space` 继续补字段、`Ctrl+Enter` 提交完整记录的安全路径。

### 自动更新与发布

- 正式 Release 保留 `HAM.exe` 主资产，并额外上传与其 byte-for-byte 相同的兼容资产；由于 GitHub 会归一化非 ASCII 物理文件名，兼容资产使用 `HAM-legacy.exe` 作为物理名、`HAM点名助手.exe` 作为显示 label，旧客户端仍可按中文 label 识别。
- 稳定备用清单迁移到 `main/updates/latest.json`，并继续读取旧 `codex/ham-checkin-release` 清单作为过渡兼容。
- 新增 `release.py`：从真实 PyInstaller EXE 计算 SHA256，生成 `HAM.exe`、中文兼容副本、ASCII 兼容上传副本、双条目 `SHA256SUMS.txt` 和更新清单，禁止手填散列值。
- 新增 GitHub Actions Tag 发布流程：完整测试 → 构建 EXE → 生成真实 SHA256 → 创建/刷新 Release → 回写 main 清单，并同步旧分支清单帮助 0.9.2/0.9.3 客户端跨版本升级。

### 稳定性与验证

- 增加中文设备、天线、未识别清理、用户数据迁移、自定义写入键、Release 产物和更新兼容回归测试。
- 当前测试加载器共发现 248 项；Python 3.13 与 3.14 均已用单进程完整执行 248 项并全部通过。
- Ruff 静态检查通过。
- `compileall` 通过。
- PyInstaller 6.22.0 单文件 EXE 真构建通过；0.9.4 发布产物 SHA256 为 `413419b1afc806c867e5caa4513991e7e858ec79d1164237133db306ddb5a2f7`。
- 保留原有 Excel 行身份校验、SQLite 优先写入和后台 Excel 保存机制。

## 0.9.3 (2026-08-21)

- 自动更新测试版本：用于验证启动检查、下载、SHA256 校验和替换重启流程。
- 本版本功能与 0.9.2 一致，不改变本地 `data/`、`logs/`、`backup/` 和 `config.json`。
- 下载内容出现瞬态 SHA256 不一致时，自动清理并绕过 CDN 缓存重试，最多 3 次。

## 0.9.2 (2026-08-21)

- README 增加“数据画像 → 连接 Excel → 快速点名 → 保存/更新”的图文使用流程。
- 发布版启动后后台检查 GitHub Release；下载更新前校验 SHA256，更新时保留本地数据库、备份和配置；API 限流时回退到公开更新清单。
- 打包改为单文件 `HAM点名助手.exe`，不再要求携带 `_internal` 文件夹。
- 兼容 GitHub 对中文 Release 资产 API 名称的归一化，更新检查同时识别资产名和显示标签。

## 0.9.1 (2026-08-14)
第二轮修复（P0/P1/P2/P3 + NRL Nanny 第四阶段）完成：

### P0（数据完整性）
- 撤销后重新录入不再撞序号约束：序列唯一索引改为 partial（`WHERE is_deleted=0`）+ 稳定重编号。
- 迁移禁止直接 DELETE 历史签到：冲突稳定重编号/完整字段确认后才 merge，前后计数写入 `migration_log`。
- 历史 Excel 跨日期误去重修复：`file_hash` 含文件名，业务指纹含 canonical datetime。
- 迁移 v10：重建 `checkins`/`sessions` 加外键（session_id→sessions.id）+ CHECK（is_deleted/status）。

### P1
- Excel 状态机、原子批量状态、resync 逐行校验、信号列同步、自动保存；callsign 修改规范化+校验。
- 后台 worker 独立 SQLite 连接 + `WorkerManager` 统一生命周期；设置热更新；formula 注入防护。
- 区划后缀算法、设备词典去伪、`build.py` 原子可回滚部署。

### P2
- `sync_state` 主键改 `(source, source_uid)`；QTH 模糊不丢歧义地点（跨城歧义强制候选）。
- 自动场次名取最大编号+1；completion 按标准值频率排序；session stats duplicate 定义明确。
- `_read_rows` 批量 Range 读取；Excel 大文件导入移 worker；Retry-After 上限。
- 备份：当天已有文件也 quick_check；config 损坏保留坏文件并提示；设置页补 opacity/置顶 + 备份/恢复 UI。
- 快速录入补充 `qyt6900`、重复 `yz` 跨字段解析；未识别 token 持久化并自动补建 Excel“未识别”列。
- 场次选择限定本地数据；正常退出自动恢复上次本地进行中场次，异常终止仍进入恢复流程。
- 修改本场记录时，Excel 单行写入与 Save 移入独立 COM worker，避免慢保存阻塞主窗口。
- 输入框 `Ctrl+Z` 恢复为文字撤销，记录级撤销改为 `Ctrl+Shift+Z`；界面撤销不再同步整场 Excel 重排，整场重写 Save 失败会恢复受管列内存数据。

### P3
- `threading.excepthook` 直接挂载；非 Windows 单实例退出释放；`build.py` 防 `code` 未赋值。
- ruff 规则收敛（B023/UP015 修复后不再忽略）；依赖锁定 `requirements.txt`；旧投影 API 私有化。

### 第四阶段 NRL Nanny（只读监听）
- `providers/nrl_nanny.py` + `services/monitor_service.py`：启停/断线重连/状态机
  （offline/connecting/online/degraded/error）/最近活动/原始内容保留/候选呼号提取。
- UI「NRL 监听」页：点击候选填入 QuickInput；**绝不自动写库、绝不自动提交**。
- 网络容错测试：超时、连接重置、非法响应、空活动、请求中停止、应用退出期间停止。

## 0.9.0 (2026-08-14)
第一阶段（数据安全 / Excel / 会话 / 核心不变量）全量完成：

### 数据安全
- 测试与 benchmark 完全隔离：`Settings(path=...)` 显式配置路径；`tests/helpers/` 工厂；
  测试/bench 绝不触碰真实 `config.json`（SHA256 校验回归测试）。
- `build.py` 重构：备份/恢复 `data/ logs/ backup/ config.json`，build 失败也恢复；
  部署前保留既有 runtime，绝不覆盖 DB/backup/config。
- Windows 单实例保护（`CreateMutexW`）；重复实例拒绝启动。

### 会话状态机
- `ended` 场次只读；`end_current_session()` 清空当前；结束后提交自动新建场次；
  显式 `reopen_session()` 才能恢复；崩溃恢复顺序：读 active → 恢复 → 才建新场次。

### 数据库约束
- `UNIQUE(session_id, sequence_no)`（含并发安全分配器，迁移时去重既有重复）。
- `UNIQUE(source, source_record_id)`（部分索引，仅非空；DB 负责最终去重）。
- `source_station_state`（365dt 真增量）、`import_jobs`（导入完成状态）、
  sessions 外部键（source+uid+date）。

### Excel 数据完整性
- Excel 绑定 Session 级：切换场次断开旧绑定；无绑定显示未连接；
  指定 workbook 缺失 fail-closed，绝不回退到任意 ActiveWorkbook。
- 追加行算法按「最后一条有效数据记录」，内部空行后不会覆盖已有数据。
- `rewrite_all` 只清理受管列，保留用户列/公式列/备注列/格式。
- 行身份校验：更新前验证 sequence+callsign；不匹配搜索唯一匹配，否则 conflict。
- Excel 同步状态机：`pending/written/persisted/verified/conflict/error`；
  Save 失败不标记已同步；补同步单事务（collect→写→Save→verify→标记）。
- schema 校验：连接时缺少必要列（序号/时间/呼号/QTH）即失败。
- 一致性检查：重复/非法序列、空行后继续检查、extra/missing/field diff/identity。

### Station/Profile 投影
- `stations`/`station_profiles` 改为 `checkins` 的可重建投影（按时间聚合），
  编辑/撤销/改呼号绝不 count+1；`last_seen` 不因导入顺序回退。

### 第二阶段（Parser / 365dt / 线程）
- Parser 建议模型：历史只进 `result.history`，Enter 只提交显式字段，Tab 接受历史。
- 模糊匹配 margin：`top1-top2 >= fuzzy_margin` 才自动接受，否则强制候选。
- 呼号规则强化：`/` 后缀需主体+后缀合法（`BA4XXX/P` 接受，`///` 拒绝）。
- 365dt 真增量：per-callsign count 变化/未同步/失败才拉取；UID 隔离；
  partial 失败 + retry；max_fetch 不双倍；默认规模 200。
- 同步线程：`sync_in_progress` 单任务；worker 连 `done` 信号；run() 总异常保护。

### 第三阶段（导入 / 配置 / 备份 / 迁移）
- Excel 导入原子化：单事务写 raw_imports+checkins，失败整体回滚（0 half-import）。
- 导入 job 状态：只有 completed 才整文件跳过；跨文件业务指纹去重；`.xlsx` only。
- 时间规范化：数据库统一 `YYYY-MM-DDTHH:MM:SS`（`2000/20:00/20:00:00/datetime` 全标准化）。
- Settings 原子写（tmp→fsync→replace）失败返回 False，UI 明确提示。
- 备份：temp → backup API → quick_check → 原子改名 + metadata.json；新增恢复能力。
- 迁移：v3~v7，v1/v2→latest 迁移测试 + 去重测试。

## 0.8.0
历史版本（V2 增量同步、模糊匹配、撤销等）。
