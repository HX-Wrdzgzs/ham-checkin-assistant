<p align="center">
  <img src="docs/assets/project-cover.jpg" alt="HAM 点名助手趣味项目标识" width="320">
</p>

<p align="center"><sub>趣味封面，仅作项目展示；不代表任何协会、机构或个人的官方宣传、授权或背书。</sub></p>

# HAM 点名助手

面向业余无线电中继点名、主控现场的 **Windows 本地点名录入助手**。当前唯一现行产品是 **C# / .NET 10 / WPF / SQLite Native 版**；根目录 Python 0.9.4 及更早代码只作为历史兼容、旧数据格式与发布工具保留，不是当前产品运行时。

**作者：** BA4THG（HX-Wrdzgzs） · 原作者 / 开发与维护 · <https://github.com/HX-Wrdzgzs/ham-checkin-assistant>

## 下载、应用更新与使用说明

| 入口 | 说明 |
| :--- | :--- |
| [下载最新版](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/latest) | Windows 安装包与便携版 |
| [应用更新](CHANGELOG.md) | 查看各版本变更记录 |
| [发布公告](release-notes/v1.0.22.md) | 查看当前版本详细更新内容 |
| [图文使用说明书](docs/USER-MANUAL.md) | 安装、点名、场次管理、导出与常见问题 |
| [问题反馈](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/issues) | 提交 Bug 和功能建议 |

### 最新版本：v1.0.22

- Native WPF 界面重写，统一主题与交互状态。
- 优化快捷键、点名建议、记录分页与 Excel 导出。
- 完善资料库状态、安装流程与迁移预检。

[下载安装包 HAM-Setup.exe](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/download/v1.0.22/HAM-Setup.exe) · [完整发布说明](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/tag/v1.0.22)

已安装用户可在应用的 **关于 → 检查更新** 中查看新版。

> 源码版本和 Release 存在，不代表真实桌面、DPI、IME、读屏、现场设备或生产库迁移已经验收；这些项目仍需在目标机器上完成。安装包当前未签名，Windows 可能提示“未知发布者”。

## 快速开始

安装后打开程序，在“快速点名”输入一行，例如：

```text
BA4AAA NJXW PD780 4.2M 5W
```

预览只显示规范化结果，不会改写输入框原文；按 **Enter** 后才写入 SQLite。无法可靠识别的 token 会保留为“待修正”内容，不会静默丢弃。

## 主要功能

- **快速点名**：呼号、QTH、设备、天线、功率的本地实时解析；字段顺序可变；主窗口与快速小窗共享场次和提交服务。
- **呼号记忆与建议撤销**：已确认记录按字段提供半透明建议，只有明确点击才应用；QTH/呼号提示建议可撤销，不撤销手动输入或已提交记录。
- **场次与记录**：新建、选择、编辑、结束场次；结束场次只读；记录显式提交后写入 SQLite；记录页支持分页、总数、加载更多、跳到最早、字段编辑与导出。
- **资料库**：内置行政区/现场别名；可读取已安装的 `miit_radio_catalog.db`、`qth_places.db`、`qth_admin.db`；搜索和 QTH 树离线使用，资料库状态明确显示忙碌/取消/失败/未配置。
- **Excel**：可选导入、导出和显式同步；Excel 不在提交热路径中，导出失败不会删除已写入 SQLite 的记录。
- **手机内网点名**：PC 显式启动接收服务，同一私网手机用 URL + PIN 访问，提交必须由 PC 确认后写入 SQLite；应用不会自动监听端口或修改防火墙。
- **录屏 / 麦克风**：只采集软件窗口客户区，输出 MP4；麦克风默认关闭，采集失败不会回退到桌面截屏。
- **界面**：跟随系统/浅色/深色三主题，高对比优先；页面、快速小窗与对话框统一状态样式；快捷键可持久化并做作用域冲突检查。
- **安装与更新**：安装包为每用户安装；关于页支持 GitHub Release 检查与 SHA-256 校验；安装包用于首次安装/修复，自动更新仍更新应用本体。

## 下载与安装

1. 下载 [HAM-Setup.exe](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/download/v1.0.22/HAM-Setup.exe)。
2. 双击安装；默认安装到 `%LOCALAPPDATA%\Programs\HAM点名助手`，无需管理员权限。
3. 安装加载页会轮播 Tips；点“开始安装”继续，实际进度页只有取消，没有上一步/下一步。
4. SmartScreen 提示“未知发布者”时，可选择“更多信息 → 仍要运行”。安装包未签名；SHA-256 只证明完整性，不等同代码签名。
5. 卸载不会删除 `%LOCALAPPDATA%\HAM点名助手` 中的数据库、配置、备份与日志。删除前请自行备份。

便携运行或应用内自动更新使用 Release 中的 `HAM.exe`（win-x64 自包含单文件）。

## 数据位置

默认根目录：

```text
%LOCALAPPDATA%\HAM点名助手\
```

| 路径 | 内容 |
|---|---|
| `data\ham_checkin_native.db` | 当前 Native 数据库（场次、签到、映射、审计） |
| `data\ham_checkin.db` | 旧 Python 版数据（只读兼容/迁移源；不会自动替换） |
| `data\miit_radio_catalog.db` | 工信部电台型号目录（可选） |
| `data\qth_places.db` / `qth_admin.db` | 地点包/行政区数据（可选，只读加载） |
| `backup\` | 备份根；Native 备份在 `backup\native`，恢复副本在 `backup\native\restored` |
| `config.json` | 主题、快捷键等本地配置 |
| `logs\` / `cache\` | 日志与缓存 |

数据库迁移、恢复或删除前请先复制整个 `%LOCALAPPDATA%\HAM点名助手` 目录；不要直接删除或覆盖旧库。

## 构建与测试

本机开发使用 .NET 10 SDK（示例路径 `%USERPROFILE%\.codex\dotnet10\dotnet.exe`）：

```powershell
$dotnet10 = "$env:USERPROFILE\.codex\dotnet10\dotnet.exe"

& $dotnet10 restore .\native\HamCheckin.Native.sln --runtime win-x64
& $dotnet10 build .\native\HamCheckin.Native.sln -c Release --no-restore

$env:HAM_CHECKIN_NATIVE_UI_TEST = '1'
& $dotnet10 test .\native\HamCheckin.Native.sln -c Release --no-build `
  --filter "Category!=Hardware"
```

- `Category!=Hardware` 覆盖合成 SQLite、分页、备份、迁移、主题/页面与 ViewModel；真实麦克风/录屏需 `HAM_CHECKIN_NATIVE_HARDWARE_TEST=1` 和真实设备。
- Release CI 的桌面依赖 UI testhost 可能因无交互桌面而中止，当前为非阻断；Core/Python 为阻断门禁。真实 WPF 桌面、DPI、IME、读屏必须单独验收。
- 安装包构建：先 `dotnet publish ... -p:PublishSingleFile=true`，再使用 `installer/ham-checkin.iss` 的 Inno Setup 6 脚本；详见 [安装器说明](installer/README.md)（如无该文件，以 `installer/ham-checkin.iss` 为准）。

## 文档

- [完整用户手册](docs/USER-MANUAL.md)
- [Native 工程说明](native/README.md)
- [旧版 SQLite 兼容说明](native/docs/LEGACY-COMPATIBILITY.md)
- [Native 架构](native/docs/ARCHITECTURE.md)
- [UI 信息架构](docs/UI_INFORMATION_ARCHITECTURE.md) / [UI 设计规范](docs/UI_DESIGN_SPEC.md)
- [变更日志](CHANGELOG.md) / [v1.0.22 发布公告](release-notes/v1.0.22.md)
- [项目上下文](docs/PROJECT_CONTEXT.md) / [决策记录](docs/DECISIONS.md) / [问题索引](docs/ISSUE_INVENTORY.md)

## 项目结构

```text
native/src/HamCheckin.Native.App        WPF、视图、ViewModel、主题、录屏/麦克风入口
native/src/HamCheckin.Native.Core       解析、目录、SQLite、Excel、更新、兼容迁移
native/src/HamCheckin.Native.Benchmarks 性能基准
native/tests/HamCheckin.Native.Tests    Core/集成测试
native/tests/HamCheckin.Native.UiTests  WPF UI 测试
installer/                              Inno Setup 安装器与中文 Tips
docs/                                   用户手册、项目上下文、UI 规范、审计资料
```

## 状态与限制

- 旧库公共迁移 allowlist **仍为空**：预检 fail-closed，不读取源库、不创建备份；生产库迁移未开放。见 [兼容说明](native/docs/LEGACY-COMPATIBILITY.md)。
- 安装包未签名；自动更新当前按 `HAM.exe` 下载并用 SHA-256 校验，不含代码签名、旧 EXE 回滚或安装器握手。
- 真实 Windows 10/11、100/125/150/200% DPI、多屏/混合 DPI、真实 IME、Narrator/读屏、真实手机局域网、录屏/麦克风与自包含发布体积仍需现场验收。
- 所有测试与验收应使用合成 SQLite / 唯一临时目录；不要用生产库或用户 Excel 做回归。
- Python 0.9.4 是历史产品/兼容材料，不是当前 Native 目标机的运行依赖，也不代表当前 UI 已通过旧 Python 测试。

## 许可与署名

[MITNC-1.0](LICENSE) · [许可说明](legal/README.md) · [第三方许可](legal/THIRD-PARTY-NOTICES.md)

当前仓库由 BA4THG（HX-Wrdzgzs）有权授权的原创内容采用 MITNC-1.0。第三方组件保留各自许可；[历史 AAL 文本及签名](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/tree/a6f429cf969462a3bb308e54b719afcfef06f8cd/legal)保留供旧版本使用，旧版本的许可不变。

应用内启动署名保留，不把启动展示作为 MITNC-1.0 的额外再分发条件。MITNC-1.0 的署名和再分发要求以许可原文为准。

## 致谢

- **木东科技**：倾情赞助与不可估量的精神支持。
- **BD4RFG**：致谢（不参与代码署名）。

## 历史

Python 0.9.4 及更早代码、旧数据格式和发布工具保留在仓库中，仅用于历史兼容与旧数据迁移研究；当前产品的功能、界面和验收以 Native C#/.NET 10/WPF 工程为准。历史文件不会因“旧”而删除。
