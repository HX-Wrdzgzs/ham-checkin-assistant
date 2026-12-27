using System.Windows;
using System.Windows.Controls;
using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.App.Views;

/// <summary>
/// 「训练数据收集」与「参与众包贡献」开启前的隐私协议弹窗：正文必须滚动到底，
/// 「我已阅读并同意」才可用；取消或关窗一律视为不同意。
/// </summary>
public partial class PrivacyAgreementWindow : Window
{
    private const string AgreementBody =
        $"""
        一、本地收集哪些数据
        仅当你开启「训练数据收集」后，本机才会在每次成功提交点名记录时写入一条训练样本。样本包含：
        · 点名七字段：呼号、QTH、设备、天线、发射功率、信号报告、备注；
        · 原始输入文本，以及未识别的 token 与原文；
        · 规则解析结果与最终确认值；
        · 解析来源、解析器版本；
        · 样本来源与输入通道；
        · 创建时间、确认时间；
        · 本机场次编号、记录编号；
        · 字段被人工修改时的改前值、改后值、被修改的字段与修改来源。
        不收集：日志、本机路径、数据库路径、任何令牌、与点名无关的文件。

        二、存储位置与用户控制
        训练样本仅保存在本机 %LOCALAPPDATA%\HAM点名助手 的 SQLite 数据库中的独立表，与正式点名数据同库不同表。
        关闭「训练数据收集」后不再新增样本；你可以随时在「训练数据」页将样本导出为 JSONL、编辑、删除或清空。
        训练数据不影响点名与导出；没有原始输入时不会伪造原始输入。

        三、可选的上传（众包贡献）
        只有你另行开启「参与众包贡献」并确认本协议后，本机才会把已确认样本上传到 {TrainingServiceDefaults.DefaultEndpoint}（默认服务地址；可在设置中修改，留空则禁用上传）。
        上传前会对自由文本打码：手机号、身份证、邮箱、QQ 或微信替换为 <redacted>，备注截断为 120 字符。
        不会上传：场次名称、本机路径、数据库路径、日志、任何令牌。
        贡献者令牌在本机随机生成，服务端只保存它的 SHA-256 摘要。
        你可以随时暂停众包贡献（立即清空待上传队列）或撤回已上传的样本。

        四、匿名使用统计
        本软件每天最多向同一服务发送一次匿名使用统计：本机生成的随机安装 ID、应用版本、操作系统平台，用于统计活跃用户数与版本分布。
        不发送呼号、点名记录、原始输入或任何个人信息。
        IP 地址仅以加盐哈希形式短暂用于限流（3 天后自动清理），不保存原文。
        你可以在设置中随时关闭匿名使用统计。

        五、其他
        本协议版本为 {TrainingConsentPolicy.CurrentVersion}；不同意本协议不影响点名、导出等核心功能。
        仅当你点击「我已阅读并同意」后，上述需要同意的功能才会开启。
        """;

    public PrivacyAgreementWindow()
    {
        InitializeComponent();
        VersionText.Text = $"版本 {TrainingConsentPolicy.CurrentVersion} · 生效日期 2026-12-27";
        AgreementText.Text = AgreementBody;
        AgreementScroll.ScrollChanged += AgreementScroll_ScrollChanged;
        Loaded += (_, _) =>
        {
            // 让滚动区先拿到键盘焦点：Tab/方向键/PageDown/End 都能滚动阅读协议。
            AgreementScroll.Focus();
            UpdateAgreeAvailability();
        };
    }

    /// <summary>用户是否点击了「我已阅读并同意」；取消或关窗保持 false。</summary>
    public bool Accepted { get; private set; }

    private void AgreementScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateAgreeAvailability();

    private void UpdateAgreeAvailability()
    {
        if (AgreeButton.IsEnabled)
        {
            return;
        }

        // 布局尚未完成时 Extent/Viewport 还是 0，此时不能判定「内容无需滚动」。
        if (AgreementScroll.ExtentHeight <= 0 || AgreementScroll.ViewportHeight <= 0)
        {
            return;
        }

        if (AgreementScroll.ExtentHeight <= AgreementScroll.ViewportHeight + 1
            || AgreementScroll.VerticalOffset + AgreementScroll.ViewportHeight >= AgreementScroll.ExtentHeight - 2)
        {
            AgreeButton.IsEnabled = true;
        }
    }

    private void AgreeButton_Click(object sender, RoutedEventArgs e)
    {
        Accepted = true;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
