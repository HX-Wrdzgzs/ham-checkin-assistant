# 第三方组件与许可

本项目自身代码以 [Attribution Assurance License](LICENSE.txt)（AAL）授权；下列第三方组件**保留各自原许可**，不被 AAL 覆盖。本文件只做归属与许可声明，不复制各组件全文；完整条款以各组件随包附带的 LICENSE 或其官方仓库为准。

## 一、随产品分发的运行时与库

| 组件 | 版本 | 许可 | 出现在 |
|---|---|---|---|
| QRCoder | 1.6.0 | MIT | 应用（手机内网点名二维码） |
| Microsoft.Data.Sqlite | 10.0.12 | MIT | Core（本地 SQLite 存储） |
| DocumentFormat.OpenXml | 3.1.1 | MIT | Core（Excel 导入/导出/同步） |
| Microsoft.AspNetCore.App 共享框架 | .NET 10 | MIT | 应用（内网 Kestrel 收件服务） |
| .NET 10 运行时与基础类库 | 10.0.x | MIT + Microsoft Third-Party Notices | 自包含单文件发布（`HAM.exe` / 安装包内主程序） |

自包含发布会把 .NET 运行时一并打进 `HAM.exe`；其第三方声明随 .NET SDK 附带（`ThirdPartyNotices.txt`），不逐条复制到本仓库。

## 二、构建与测试工具（不随产品分发）

| 组件 | 版本 | 许可 | 用途 |
|---|---|---|---|
| Microsoft.NET.Test.Sdk | 17.12.0 | MIT | 测试宿主 |
| xunit | 2.9.2 | Apache-2.0 | 单元/集成测试 |
| xunit.runner.visualstudio | 2.8.2 | Apache-2.0 | 测试运行器 |
| Inno Setup 6 | 6.7.x | Inno Setup License | 生成 `HAM-Setup.exe` |

## 三、单独说明的第三方文件

| 文件 | 来源 | 许可 | 说明 |
|---|---|---|---|
| `installer/ChineseSimplified.isl` | jrsoftware/issrc（Inno Setup 官方简体中文翻译） | Inno Setup License | 仅用于安装器界面本地化，未修改条款 |

## 四、本项目自有资产

| 资产 | 说明 |
|---|---|
| `native/src/HamCheckin.Native.App/Assets/logo-icon.ico`、`logo-poster.jpg` | 本项目品牌图标 |
| `native/src/HamCheckin.Native.App/Assets/` 下其余界面素材 | 本项目界面实现 |
| 界面文字、图标字形（`⌨ ▤ ◫ ● ☎ ⚙` 等） | 使用 Windows 系统字体（Microsoft YaHei）渲染，不随包分发字体文件 |

> 仓库内的 `.venv/`、`artifacts/` 只是本机开发/工具缓存，不进入安装包，也不属于分发给用户的内容。
> 历史 Python 0.9.4 目录是本项目自有历史代码，仅作兼容与发布工具保留。

## 五、代码来源审计

- Git 全部历史只有两个作者身份：`HX-Wrdzgzs <141598320+HX-Wrdzgzs@users.noreply.github.com>` 与 `github-actions[bot]`（发布自动化）。
- 未发现其他人类贡献者，因此没有需要单独协商许可的第三方代码。
- `native/src`、`native/tests` 内未发现任何 `Copyright (c)` / `SPDX-License-Identifier` / "Licensed under" 的第三方代码头。
- 若品牌素材实际来自第三方，需要作者补充来源与授权说明；仓库内没有能证明来源的证据。
