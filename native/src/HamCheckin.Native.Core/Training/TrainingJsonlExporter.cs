using System.Globalization;
using System.Text.Json;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// JSONL 导出（契约 §3）：每行一个自描述样本，UTF-8 无 BOM，换行恒 \n，
/// 键序由 <see cref="TrainingSampleJson"/> 固定，顺序由调用方的
/// <see cref="TrainingDataStore.QuerySamplesAsync"/> 保证为 created_at ASC, id ASC。
/// </summary>
public static class TrainingJsonlExporter
{
    private static readonly byte[] LineBreak = [(byte)'\n'];

    /// <summary>默认文件名 hamcheckin-training-YYYYMMDD-HHmmss.jsonl（本地时间）。</summary>
    public static string CreateFileName(DateTime localTime) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"hamcheckin-training-{localTime:yyyyMMdd-HHmmss}.jsonl");

    /// <summary>写 JSONL 并返回写入的行数。样本应已按筛选条件取好（默认只含已确认）。</summary>
    public static async Task<int> ExportAsync(
        Stream destination,
        IEnumerable<TrainingSample> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(samples);

        var lines = 0;
        foreach (var sample in samples)
        {
            using (var writer = new Utf8JsonWriter(destination))
            {
                TrainingSampleJson.WriteSample(writer, sample);
            }

            await destination.WriteAsync(LineBreak, cancellationToken).ConfigureAwait(false);
            lines++;
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        return lines;
    }
}
