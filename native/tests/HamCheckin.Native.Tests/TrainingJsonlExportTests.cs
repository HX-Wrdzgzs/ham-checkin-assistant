using System.Text;
using System.Text.Json;
using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.Tests;

/// <summary>
/// JSONL 导出契约（§3）：UTF-8 无 BOM、行分隔恒 \n、每行一个自描述合法 JSON、
/// final 七字段固定序、edits 非空时必须序列化（历史回归点）。
/// </summary>
public sealed class TrainingJsonlExportTests
{
    private static readonly string[] OrderedFields = ["callsign", "qth", "device", "antenna", "power", "signal", "note"];

    [Fact]
    public async Task ExportWritesOneLinePerSampleInUtf8WithoutBom()
    {
        var samples = new[]
        {
            TrainingSamples.Create("sample-a", createdAt: "2026-12-01T08:00:00Z"),
            TrainingSamples.Create("sample-b", createdAt: "2026-12-01T08:01:00Z")
        };

        var (bytes, lines) = await ExportAsync(samples);

        Assert.Equal(2, lines);
        Assert.False(HasUtf8Bom(bytes), "JSONL 不得带 BOM。");
        Assert.DoesNotContain((byte)'\r', bytes);
        var text = Encoding.UTF8.GetString(bytes);
        var split = text.Split('\n');
        Assert.Equal(3, split.Length);
        Assert.Equal(string.Empty, split[^1]);
        Assert.All(split[..2], static line => Assert.False(string.IsNullOrWhiteSpace(line)));
    }

    [Fact]
    public async Task EachLineIsAValidSampleWithSchemaAndSevenFinalKeysInFixedOrder()
    {
        var samples = new[] { TrainingSamples.Create("sample-a"), TrainingSamples.Create("sample-b") };

        var (bytes, _) = await ExportAsync(samples);
        var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            Assert.Equal("hamcheckin.training.sample/1", root.GetProperty("schema").GetString());
            Assert.True(root.GetProperty("confirmed").GetBoolean());
            Assert.Equal("rule", root.GetProperty("origin").GetString());
            Assert.Equal("keyboard", root.GetProperty("inputChannel").GetString());
            Assert.Equal(string.Empty, root.GetProperty("changedFields").GetString());

            var finalNames = root.GetProperty("final")
                .EnumerateObject()
                .Select(static property => property.Name)
                .ToArray();
            Assert.Equal(OrderedFields, finalNames);

            var parsedNames = root.GetProperty("parsed")
                .EnumerateObject()
                .Select(static property => property.Name)
                .ToArray();
            Assert.Equal(OrderedFields, parsedNames);
        }
    }

    [Fact]
    public async Task NonEmptyEditsArrayIsSerializedWithAllColumns()
    {
        var edit = new TrainingFieldEdit(
            TrainingFieldNames.Callsign,
            "BA4AAA",
            "BA4NEW",
            TrainingEditOrigin.Manual,
            oldSource: "输入",
            newSource: "人工编辑",
            appliedAt: "2026-12-02T01:02:03Z");
        var sample = TrainingSamples.Create("sample-edited") with
        {
            Final = new Dictionary<string, string>(TrainingSamples.Final("BA4NEW"), StringComparer.Ordinal),
            Edits = [edit]
        };

        var (bytes, _) = await ExportAsync([sample]);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var edits = root.GetProperty("edits");

        Assert.Equal(JsonValueKind.Array, edits.ValueKind);
        Assert.Equal(1, edits.GetArrayLength());
        var element = edits[0];
        Assert.Equal("callsign", element.GetProperty("field").GetString());
        Assert.Equal("BA4AAA", element.GetProperty("oldValue").GetString());
        Assert.Equal("BA4NEW", element.GetProperty("newValue").GetString());
        Assert.Equal("manual", element.GetProperty("editOrigin").GetString());
        Assert.Equal("输入", element.GetProperty("oldSource").GetString());
        Assert.Equal("人工编辑", element.GetProperty("newSource").GetString());
        Assert.Equal("2026-12-02T01:02:03Z", element.GetProperty("appliedAt").GetString());
        Assert.Equal("callsign", root.GetProperty("changedFields").GetString());
    }

    [Fact]
    public async Task SampleWithoutEditsExportsEmptyEditsArray()
    {
        var (bytes, _) = await ExportAsync([TrainingSamples.Create("sample-plain")]);

        using var document = JsonDocument.Parse(bytes);
        var edits = document.RootElement.GetProperty("edits");

        Assert.Equal(JsonValueKind.Array, edits.ValueKind);
        Assert.Equal(0, edits.GetArrayLength());
    }

    [Fact]
    public async Task UnavailableRawInputIsExportedEmptyAndFlaggedFalse()
    {
        var sample = TrainingSamples.Create(
            "sample-manual",
            origin: TrainingOrigin.Manual,
            rawInputAvailable: false,
            rawInput: string.Empty,
            checkinId: null);

        var (bytes, _) = await ExportAsync([sample]);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;

        Assert.False(root.GetProperty("rawInputAvailable").GetBoolean());
        Assert.Equal(string.Empty, root.GetProperty("rawInput").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("checkinId").ValueKind);
        Assert.Equal("manual", root.GetProperty("origin").GetString());
    }

    [Fact]
    public async Task ExportingNothingWritesNothing()
    {
        var (bytes, lines) = await ExportAsync(Array.Empty<TrainingSample>());

        Assert.Equal(0, lines);
        Assert.Empty(bytes);
    }

    [Fact]
    public void CreateFileNameUsesLocalTimestamp()
    {
        Assert.Equal(
            "hamcheckin-training-20261201-080910.jsonl",
            TrainingJsonlExporter.CreateFileName(new DateTime(2026, 12, 1, 8, 9, 10)));
    }

    private static async Task<(byte[] Bytes, int Lines)> ExportAsync(
        IReadOnlyList<TrainingSample> samples)
    {
        using var stream = new MemoryStream();
        var lines = await TrainingJsonlExporter.ExportAsync(stream, samples);
        return (stream.ToArray(), lines);
    }

    private static bool HasUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
}
