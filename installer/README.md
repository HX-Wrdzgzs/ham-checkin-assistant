# HAM 点名助手 · 安装器（Inno Setup 6）

本目录存放 Windows 安装包脚本。当前 Release 的 `HAM-Setup.exe` 由 **Inno Setup 6** 编译，默认每用户安装，不要求管理员权限。

## 前置

- Windows x64。
- Inno Setup 6.7.x（本机路径示例：`%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`）。
- 已用 .NET 10 发布自包含单文件：

```powershell
dotnet publish .\native\src\HamCheckin.Native.App\HamCheckin.Native.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -o .\release\native-publish `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true
```

## 构建

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" .\installer\ham-checkin.iss
```

输出：`release\HAM-Setup.exe`（版本取自 `ham-checkin.iss` 的 `AppVersion`，当前 `1.0.22`）。

## 文件

| 文件 | 用途 |
|---|---|
| `ham-checkin.iss` | 安装脚本：每用户安装、快捷方式、卸载、Tips 页、中文语言。 |
| `tips.zh-CN.txt` | 27 条安装 Tips；`- ` 开头为轮播内容，`#` 为分类/注释。 |
| `ChineseSimplified.isl` | Inno Setup 官方简体中文翻译（来自 `jrsoftware/issrc/Files/Languages`）。 |

## 安装行为

- 默认目录：`%LOCALAPPDATA%\Programs\HAM点名助手`；`PrivilegesRequired=lowest`，无 UAC。
- 快捷方式：开始菜单固定创建；桌面可选（默认不勾选）。
- 卸载只删除 `{app}` 与快捷方式/卸载项；**不删除** `%LOCALAPPDATA%\HAM点名助手` 的数据库、配置、备份、日志。
- Tips 页在“选择目标位置”之后：隐藏“上一步”，把“下一步”改为“开始安装”，跳过 Inno 默认“准备安装”页；实际安装进度页只有“取消”。
- Tips 每 2.8 秒轮换；假进度条仅作加载反馈，不构成时间承诺。
- 页面切换/取消/退出时 KillTimer，避免自定义页销毁后计时器继续回调。

## 签名与发布

- 当前安装包**未签名**；Windows SmartScreen 可能提示未知发布者。SHA-256 只证明完整性，不等同代码签名。
- 当前 Release 的 `HAM-Setup.exe` 由本地/手动 ISCC 构建后上传；GitHub Actions 尚未集成 Inno 构建步骤（后续可加 `choco install innosetup` + ISCC）。
- 不要把用户数据库、Excel、日志或截图打进安装包。

## 安装页截图

安装页截图由本机验收生成，不随仓库提交；如需截图可在 Release 说明或用户手册中查看文字说明。

> 真实安装/卸载/升级、DPI、IME、读屏仍需在目标机验收。
