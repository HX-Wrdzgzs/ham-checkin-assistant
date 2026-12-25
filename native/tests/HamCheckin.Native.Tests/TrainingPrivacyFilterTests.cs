using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.Tests;

/// <summary>
/// 上传前打码（契约 §6）：手机号/身份证/邮箱/QQ 微信一律替换为占位符，前后文保留；
/// tokens 与 rawInput 同源同步打码；二次打码必须幂等（含 ContentHash）。
/// </summary>
public sealed class TrainingPrivacyFilterTests
{
    private const string Marker = TrainingPrivacyFilter.RedactionMarker;

    [Theory]
    [InlineData("联系电话13812345678", "13812345678")]
    [InlineData("身份证320102199001011234", "320102199001011234")]
    [InlineData("邮箱abc@example.com", "abc@example.com")]
    [InlineData("备注 微信:abc12345", "abc12345")]
    [InlineData("加我qq 88886666", "88886666")]
    public void RedactTextMasksSensitiveFragmentAndKeepsSurroundingText(string input, string secret)
    {
        var redacted = TrainingPrivacyFilter.RedactText(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains(Marker, redacted, StringComparison.Ordinal);
        Assert.NotEqual(input, redacted);
    }

    [Fact]
    public void RedactTextReturnsEmptyWhenWholeValueIsSensitive()
    {
        Assert.Equal(string.Empty, TrainingPrivacyFilter.RedactText("13812345678"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RedactTextReturnsEmptyForMissingValue(string? input)
    {
        Assert.Equal(string.Empty, TrainingPrivacyFilter.RedactText(input));
    }

    [Fact]
    public void RedactTextTruncatesFreeTextToTheContractLimit()
    {
        var redacted = TrainingPrivacyFilter.RedactText(new string('x', 200));

        Assert.Equal(TrainingPrivacyFilter.MaxFreeTextLength, redacted.Length);
        Assert.Equal(TrainingPrivacyFilter.MaxFreeTextLength, TrainingPrivacyFilter.RedactText(redacted).Length);
    }

    [Fact]
    public void RedactTextIsIdempotentForPartiallySensitiveText()
    {
        const string input = "备注：呼号BA4AAA 联系电话13812345678";

        var once = TrainingPrivacyFilter.RedactText(input);
        var twice = TrainingPrivacyFilter.RedactText(once);

        Assert.Equal(once, twice);
    }

    [Fact]
    public void RedactForUploadMasksTokensAndUnmatchedArraysToo()
    {
        var sample = TrainingSamples.Create(
            "sample-tokens",
            tokens: ["13812345678", "BA4AAA", "abc@example.com"],
            unmatched: ["13812345678", "NJXW"]);

        var (safe, _) = TrainingPrivacyFilter.RedactForUpload(sample);

        Assert.Equal(Marker, safe.Tokens[0]);
        Assert.Equal("BA4AAA", safe.Tokens[1]);
        Assert.Equal(Marker, safe.Tokens[2]);
        Assert.Equal(sample.Tokens.Count, safe.Tokens.Count);
        // unmatched 里整段敏感项直接丢弃，非敏感项原样保留。
        Assert.Equal(["NJXW"], safe.Unmatched);
    }

    [Fact]
    public void RedactForUploadClearsFullySensitiveNoteAndFlagsIt()
    {
        var final = new Dictionary<string, string>(TrainingSamples.Final("BA4AAA"), StringComparer.Ordinal)
        {
            [TrainingFieldNames.Note] = "13812345678"
        };
        var sample = TrainingSamples.Create(
            "sample-note",
            final: final,
            noteOrigin: TrainingNoteOrigin.Unmatched);

        var (safe, noteRedacted) = TrainingPrivacyFilter.RedactForUpload(sample);

        Assert.True(noteRedacted);
        Assert.Equal(string.Empty, safe.Final[TrainingFieldNames.Note]);
        Assert.Equal("BA4AAA", safe.Final[TrainingFieldNames.Callsign]);
        Assert.Equal(TrainingNoteOrigin.Unmatched, safe.NoteOrigin);
    }

    [Fact]
    public void RedactForUploadKeepsHarmlessNoteAndReportsNotRedacted()
    {
        var final = new Dictionary<string, string>(TrainingSamples.Final("BA4AAA"), StringComparer.Ordinal)
        {
            [TrainingFieldNames.Note] = "临时改到备用中继"
        };
        var sample = TrainingSamples.Create("sample-note", final: final);

        var (safe, noteRedacted) = TrainingPrivacyFilter.RedactForUpload(sample);

        Assert.False(noteRedacted);
        Assert.Equal("临时改到备用中继", safe.Final[TrainingFieldNames.Note]);
    }

    [Fact]
    public void RedactForUploadNeverBackfillsUnavailableRawInput()
    {
        var sample = TrainingSamples.Create(
            "sample-manual",
            origin: TrainingOrigin.Manual,
            rawInputAvailable: false,
            rawInput: string.Empty);

        var (safe, _) = TrainingPrivacyFilter.RedactForUpload(sample);

        Assert.False(safe.RawInputAvailable);
        Assert.Equal(string.Empty, safe.RawInput);
        Assert.Equal(sample.ContentHash, safe.ContentHash);
    }

    [Fact]
    public void RedactForUploadIsIdempotentIncludingContentHash()
    {
        var final = new Dictionary<string, string>(TrainingSamples.Final("BA4AAA"), StringComparer.Ordinal)
        {
            [TrainingFieldNames.Note] = "联系13812345678"
        };
        var sample = TrainingSamples.Create(
            "sample-idempotent",
            rawInput: "BA4AAA 13812345678 微信:abc12345",
            tokens: ["BA4AAA", "13812345678", "微信:abc12345"],
            unmatched: ["13812345678"],
            final: final);

        var (once, _) = TrainingPrivacyFilter.RedactForUpload(sample);
        var (twice, _) = TrainingPrivacyFilter.RedactForUpload(once);

        Assert.Equal(once.RawInput, twice.RawInput);
        Assert.Equal(once.Final.ToArray(), twice.Final.ToArray());
        Assert.Equal(once.Tokens, twice.Tokens);
        Assert.Equal(once.Unmatched, twice.Unmatched);
        Assert.Equal(once.ContentHash, twice.ContentHash);
        Assert.DoesNotContain("13812345678", once.RawInput, StringComparison.Ordinal);
        Assert.DoesNotContain("abc12345", once.RawInput, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactForUploadRejectsNullSample()
    {
        Assert.Throws<ArgumentNullException>(
            () => TrainingPrivacyFilter.RedactForUpload(null!));
    }

    [Fact]
    public void SampleConstructorRejectsRawInputWhenNotAvailable()
    {
        Assert.Throws<ArgumentException>(() => new TrainingSample(
            "sample-illegal",
            1,
            null,
            TrainingSamples.DefaultCreatedAt,
            TrainingOrigin.Manual,
            confirmed: true,
            rawInputAvailable: false,
            rawInput: "BA4AAA NJXW",
            TrainingInputChannel.Keyboard,
            Array.Empty<string>(),
            Array.Empty<string>(),
            TrainingSamples.ParserVersion,
            TrainingNoteOrigin.None,
            TrainingSamples.Parsed("BA4AAA"),
            TrainingSamples.Final("BA4AAA")));
    }
}
