# 许可与署名（legal）

本目录存放 HAM 点名助手的许可文本、作者署名信息和第三方组件说明。

| 文件 | 内容 | 当前状态 |
|---|---|---|
| `LICENSE.txt` | Attribution Assurance License（AAL）正文，已填入作者占位 | 纯文本（供比对） |
| `LICENSE.txt.asc` | 作者 GPG 清晰签名（clearsign），完整许可正文内嵌其中 | **已签名（2026-12-20）** |
| `LICENSE-signing-pubkey.asc` | 用于验签的作者公钥 | 已导出 |
| `THIRD-PARTY-NOTICES.md` | 第三方组件与其原许可 | 已提供 |

## 许可事实

- 许可证：**Attribution Assurance License（AAL）**，OSI 认可，SPDX 标识符 `AAL`。
- 正文来源：`https://raw.githubusercontent.com/spdx/license-list-data/main/text/AAL.txt` 与 `https://opensource.org/license/aal`，两者条款一致。
- 唯一改动：只替换作者相关占位，未改任何条款：
  - 版权行的年份与 `AUTHOR PROFESSIONAL IDENTIFICATION * URL "PROMOTIONAL SLOGAN FOR AUTHOR'S PROFESSIONAL PRACTICE"`（原文为 `Copyright (c) 2002 by …`）→ `Copyright (c) 2026 by BA4THG (HX-Wrdzgzs) 原作者 / 开发与维护 * https://github.com/HX-Wrdzgzs/ham-checkin-assistant "木东科技 震撼人心"`
  - 正文第 2 段里的 `<AUTHOR>` → `BA4THG (HX-Wrdzgzs)`
  - 除上述占位与版权年份外，条款 1–4 与免责段与 SPDX `AAL.txt` 逐字一致（已用下载原文做规范化比对，长度相同）。
- 作者信息（AAL 第 2 条要求的署名三要素）：
  - 姓名：**BA4THG（HX-Wrdzgzs）**
  - 职业身份：**原作者 / 开发与维护**
  - URL：**https://github.com/HX-Wrdzgzs/ham-checkin-assistant**

## 下游义务（中文摘要，以 `LICENSE.txt` 英文原文为准）

1. **可以闭源**：AAL 是 BSD 系宽松许可，允许再分发、修改和商业使用，不要求公开你的衍生程序源码。
2. **再分发源码时**：必须显著展示**经作者 GPG 签名的**许可文本，且以**可验证**的形式（保留 `.asc` 与公钥，不能只贴一份改过的纯文本）。
3. **再分发程序时**：随文档（安装目录 `legal\`）附上签名许可文本，并在**每次启动**时醒目显示作者姓名、职业身份和 URL。本程序已在主窗口首次显示区域内置该署名，安装包会把 `legal\` 一并安装。
4. 未经作者书面许可，不得用作者姓名或商标为衍生程序背书（第 3 条）。
5. 第三方组件保留各自原许可，不被 AAL 覆盖，见 `THIRD-PARTY-NOTICES.md`。

## 产品内的署名（已实现）

- 启动时主窗口内容区**底部**显示署名条：`本软件作者 / BA4THG（HX-Wrdzgzs） · 原作者 / 开发与维护 / https://github.com/HX-Wrdzgzs/ham-checkin-assistant`，约 8 秒后淡出（关闭动画时直接收起）。
- 署名条 `IsHitTestVisible=False`、`Focusable=False`，不拦截点击与键盘，启动焦点仍在快速点名输入框。
- 侧边栏底部常驻三行同名署名；窗口宽度小于 1080 像素（图标栏模式）时隐藏。
- 「关于」窗口显示 `原作者 / 开发与维护：BA4THG（HX-Wrdzgzs）` 与 `致谢：BD4RFG`。
- 安装包会把本目录的 `LICENSE.txt` / `README.md` / `THIRD-PARTY-NOTICES.md` 装到 `{app}\legal\`；`LICENSE.txt.asc` 与 `LICENSE-signing-pubkey.asc` 一旦存在也会自动带上。

## 历史记录说明

`release-notes/v1.0.22.md` 与 `v1.0.22.txt` 是**已发布版本的公告记录**，其中「BD4RFG：贡献者名单」的措辞属于当时的发布内容，按历史记录冻结、不再回改；当前所有现行文档（README、用户手册、关于窗口）统一为「致谢」。`release-notes/v1.0.19.md` 同理。

## 签名状态：已签名

- 签名对象：`LICENSE.txt`（2573 字节，UTF-8）
- 签名形式：OpenPGP 清晰签名（clearsign，`Hash: SHA256`），**完整许可正文内嵌在 `LICENSE.txt.asc` 里**，这就是 AAL 要求的「GPG-signed text」
- 签名者：`BA4THG (HX-Wrdzgzs) <HX-Wrdzgzs@users.noreply.github.com>`
- 指纹：`AE1A 560D 8C5C 0609 27CA 9591 B33D 8481 694B C42A`（短 ID `B33D8481694BC42A`）
- 密钥：rsa3072，用途 `[SC]`，生成于 2026-12-20，无过期
- 本机验签：`Good signature from "BA4THG (HX-Wrdzgzs) <…>" [ultimate]`
- 独立验签：在**全新临时 `GNUPGHOME`** 里仅导入 `LICENSE-signing-pubkey.asc` 后验签，同样 `Good signature`
- 正文一致性：从 `.asc` 解出的正文与 `LICENSE.txt` 逐字一致（2540 字符，含结尾）
- 篡改检测：改动正文一个字符后验签返回 `BAD signature`（exit 1）

下游验证方法：

```bash
gpg --import legal/LICENSE-signing-pubkey.asc
gpg --verify legal/LICENSE.txt.asc
# 期望输出：Good signature from "BA4THG (HX-Wrdzgzs) <HX-Wrdzgzs@users.noreply.github.com>"
```

（`[unknown]` 的信任告警是正常的：那是一把新导入、没有本地信任路径的公钥，不代表签名无效。）

### 安全说明（重要）

- 私钥保存在本机 `%APPDATA%\gnupg\private-keys-v1.d`，**已设置口令保护**（2026-12-20 由作者添加；此后每次签名都会要求输入该口令）。验证方式：清空 gpg-agent 缓存后用空口令签名，`gpg` 返回 `signing failed: No passphrase given`，私钥文件由 2,867 B 变为 3,102 B。
- 加口令**不影响已有签名**：`LICENSE.txt.asc`（2026-12-20 08:57:26）无需重签，`gpg --verify` 仍为 `Good signature`；指纹与 UID 未变。
- 私钥目前**没有离线备份**：只存在于这一台机器。建议作者自行导出并离线保存（不要把私钥放进本仓库或任何同步盘）：
  ```bash
  gpg --export-secret-keys --armor AE1A560D8C5C060927CA9591B33D8481694BC42A > <离线位置>\ham-signing-secret.asc
  ```
- 吊销证书已生成，请离线保存：`%APPDATA%\gnupg\openpgp-revocs.d\AE1A560D8C5C060927CA9591B33D8481694BC42A.rev`。私钥一旦丢失且没有备份，只能用这张吊销证书作废旧密钥，再生成新密钥、重签许可并在 README 更新指纹。

### 需要重签时

```bash
gpg --local-user AE1A560D8C5C060927CA9591B33D8481694BC42A --armor --clearsign --output legal/LICENSE.txt.asc legal/LICENSE.txt
gpg --armor --export AE1A560D8C5C060927CA9591B33D8481694BC42A > legal/LICENSE-signing-pubkey.asc
gpg --verify legal/LICENSE.txt.asc
```

> 签名只在本机完成，不需要、也不允许把私钥导出、读取或上传到任何地方。
