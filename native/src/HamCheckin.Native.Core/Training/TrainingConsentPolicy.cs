namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 训练数据隐私协议的现行版本：同意记录、弹窗文案与上传校验共用同一常量。
/// 协议升版后旧版本同意（如 "1"）在启动时即失效，必须重新确认后才能采集或上传。
/// </summary>
public static class TrainingConsentPolicy
{
    /// <summary>当前隐私协议版本；同意记录必须严格等于它才允许采集与上传。</summary>
    public const string CurrentVersion = "2";
}
