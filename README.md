<p align="center">
  <img src="docs/assets/project-cover.jpg" alt="HAM 点名助手项目标识" width="160">
</p>

<h1 align="center">HAM 点名助手</h1>

<p align="center">
  面向业余无线电中继点名与主控现场的 Windows 本地点名录入助手
</p>

<p align="center">
  <strong>v1.0.24</strong> · C# / .NET 10 / WPF / SQLite
</p>

<p align="center">
  <a href="https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/latest"><strong>下载最新版</strong></a> ·
  <a href="CHANGELOG.md">应用更新</a> ·
  <a href="docs/USER-MANUAL.md">使用说明书</a> ·
  <a href="https://github.com/HX-Wrdzgzs/ham-checkin-assistant/issues">问题反馈</a>
</p>

---

## 应用简介

HAM 点名助手是一款为业余无线电中继点名和主控现场设计的 Windows 工具。将呼号、QTH、设备、天线、功率等信息快速整理为一条点名记录，减少手工录入和反复切换表格的时间。

## 下载与安装

当前版本：**v1.0.24**

- [下载新版（HAM.exe）](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/download/v1.0.24/HAM.exe)
- [下载安装版（HAM-Setup.exe，v1.0.22）](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/download/v1.0.22/HAM-Setup.exe)
- [查看全部版本](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases)

安装无需管理员权限。已安装用户可在软件的「关于 → 检查更新」中获取新版。

> 当前安装包未签名，Windows 可能显示未知发布者。请从本仓库 Release 下载，并核对其中的 SHA-256 校验文件。

## 主要功能

- **快速点名**：输入呼号、QTH、设备、天线与功率，自动识别字段。
- **呼号记忆**：根据已确认的历史记录提供建议，手动确认后应用。
- **场次管理**：新建、编辑、结束点名场次，查询及编辑通联记录。
- **本地资料库**：支持离线查询行政区、地点及已安装的电台设备资料。
- **Excel 导入与导出**：便于整理、保存和共享点名记录。
- **手机内网点名**：手机通过局域网提交，电脑确认后保存。
- **录屏与麦克风**：支持录制应用窗口，麦克风默认关闭。
- **个性化设置**：支持浅色、深色及跟随系统主题，自定义快捷键。
- **训练数据收集**：默认关闭；本地存储点名样本并支持 JSONL 导出，众包贡献需自建后端。

点名数据存储在本机 SQLite 数据库中，常规录入无需联网。

## 快速开始

1. 安装并启动 HAM 点名助手。
2. 创建或选择本次点名场次。
3. 在快速点名输入框录入信息，例如：

```text
BA4AAA NJXW PD780 4.2M 5W
```

4. 核对解析结果，按 Enter 保存。
5. 点名结束后可导出 Excel 表格。

不确定的字段会保留待修正，建议核对后再提交。

[查看完整图文使用说明书](docs/USER-MANUAL.md)（包含安装、界面操作与常见问题）

## 应用更新

### v1.0.24

- 修复应用内「检查更新 → 下载并更新」后程序退出但不替换不重启：更新脚本启动命令改为 `cmd /d /s /c ""…""`（此前引号被 cmd 剥离，脚本从未执行）；等待循环 `timeout` 改 `ping`。
- 备用更新清单 `updates/latest.json` 现在写入发行说明（`release_notes`），GitHub API 超时/限流回退时也能显示更新说明。
- 提示：v1.0.22 / v1.0.23 的更新器仍带此缺陷，请手动下载本版 `HAM.exe` 覆盖安装目录或直接运行；从 v1.0.24 起应用内自动更新可用。

[完整更新日志](CHANGELOG.md) · [本版发布公告](release-notes/v1.0.24.md)

## 训练数据与模型接口（1.0.23 新增，默认全部关闭）

- **本地收集**：设置 →「模型训练数据」开启「训练数据收集」后，每次**成功提交**写入一条训练样本（呼号 / 设备 / 天线 / 发射功率 / QTH / 信号报告 / 备注七字段，另含原始输入、规则解析结果、人工确认状态、时间、解析器版本）；「备注」取自该条记录的未识别原文；**没有原始输入的记录不会伪造原始输入**（`rawInputAvailable=false` 时 `rawInput` 为空串）；字段被人工修改时追加编辑记录（改前 / 改后 / 改了哪些字段 / 来源），提交即视为「用户确认」。
- **逻辑隔离**：样本与正式数据同在一个 SQLite 文件的不同表中，清空训练数据不会删除或改动任何点名记录。
- **管理与导出**：左侧导航「训练数据」页提供样本统计、筛选、编辑（七字段）、删除与清空（二次确认）；导出 **JSONL**（UTF-8 无 BOM、每行一个 JSON，可按当前场次导出，导出前提示确认数据使用权限）；未确认样本不会被当作正确标签；逐条上传状态目前只有运行期观测值，「重试失败项」只处理 `failed`，被服务端拒绝（rejected）的样本没有单独重试入口。
- **众包贡献**：只有「收集开启 + 已填服务地址 + 确认过一次隐私说明」才能开启，是否公开展示贡献者呼号是另一项独立授权；上传前本地对自由文本打码（手机号 / 身份证 / 邮箱 / QQ / 微信 → `<redacted>`），服务端另有 PII 兜底校验；断网按指数退避重试，支持撤回与随时停止贡献；**上传失败或后端不可达不影响点名**；客户端不含任何管理密钥或数据库凭据，贡献令牌本机随机生成、服务端只存 SHA-256。Worker 源码、D1 迁移与中文部署教程见 [server/cloudflare/README.md](server/cloudflare/README.md)；**未部署后端时上传保持禁用**（界面显示「未配置服务地址」）。
- **自主模型接口（已预留，未启用）**：`IInferenceService` 与请求/响应 DTO 契约已定义（七字段提取、字段级置信度、陌生呼号标记、超时/取消），本版只提供 `NullInferenceService`（返回「不可用」，**不伪装结果**），未接入任何第三方 AI API、未引入 ONNX 运行库、界面不提供 AI 入口；**目前没有训练好的模型可用**，HX-CheckinNet 训练完成后按契约实现即可替换，点名流程无需改动。

## 使用说明与反馈

- 遇到使用问题，请先阅读[图文说明书](docs/USER-MANUAL.md)。
- 数据保存在 `%LOCALAPPDATA%\HAM点名助手`，卸载不会自动删除这些数据；迁移、恢复或删除前请备份。
- 旧数据库迁移暂未开放；录屏、内网点名等功能仍需在实际设备上验证。
- 如发现问题或有功能建议，欢迎在 [GitHub Issues](https://github.com/HX-Wrdzgzs/ham-checkin-assistant/issues) 反馈。

## 许可与署名

[MITNC-1.0](LICENSE) · [许可说明](legal/README.md) · [第三方许可](legal/THIRD-PARTY-NOTICES.md)

由 BA4THG（HX-Wrdzgzs）有权授权的原创内容采用 MITNC-1.0，第三方组件遵循各自许可，已发布版本仍适用对应版本的许可。应用内启动署名保留，许可及再分发要求以许可原文为准。

## 致谢

- **木东科技**：倾情赞助与不可估量的精神支持。
- **BD4RFG**：致谢（不参与代码署名）。
