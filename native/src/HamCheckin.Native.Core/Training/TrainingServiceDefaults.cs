namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 训练数据与匿名统计共用的默认服务基址：Cloudflare Worker 默认服务，
/// 不带 <c>/v1</c> 前缀和尾斜杠（调用方自行拼接相对路径）。
/// </summary>
public static class TrainingServiceDefaults
{
    public const string DefaultEndpoint = "https://hamtrain.2338680148.workers.dev";
}
