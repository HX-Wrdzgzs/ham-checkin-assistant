using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.Tests;

/// <summary>
/// 训练样本库与设置（契约 §1/§2/§3）。每个用例自带独立临时 SQLite（schema v4），
/// 只走公开 API + 只读 SQL；不启动 UI、不访问网络与生产库。
/// </summary>
public sealed class TrainingDataStoreTests
{
    private static readonly string[] TrainingSettingKeys =
    [
        "training.capture.enabled",
        "training.contribution.enabled",
        "training.contribution.endpoint",
        "training.contribution.endpoint_touched",
        "training.contribution.token",
        "training.contribution.contributor_callsign",
        "training.contribution.public_callsign",
        "training.privacy.consent_version",
        "training.privacy.consented_at",
        "training.contribution.stopped_at",
        "usage.analytics.enabled",
        "usage.install_id",
        "usage.last_ping_day"
    ];

    [Fact]
    public async Task NewDatabaseDefaultsToCaptureOffAndZeroSamples()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        var capture = await fixture.Training.GetSettingAsync("training.capture.enabled");
        var contribution = await fixture.Training.GetSettingAsync("training.contribution.enabled");
        var stats = await fixture.Training.GetStatisticsAsync();

        // 默认行由 NativeStore 建表时写入；"false" 与 "0" 对 App 都是关闭（TrainingSettingsKeys.IsOn）。
        Assert.Equal("false", capture);
        Assert.Equal("false", contribution);
        Assert.Equal(0, stats.TotalSamples);
        Assert.Equal(0, stats.ConfirmedSamples);
        Assert.Equal(0, stats.TotalEdits);
        Assert.Empty(await fixture.Training.QuerySamplesAsync());
    }

    [Fact]
    public async Task DefaultSettingRowsSurviveInitializeOnEveryOneOfTheThirteenKeys()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        foreach (var key in TrainingSettingKeys)
        {
            Assert.NotNull(await fixture.Training.GetSettingAsync(key));
        }

        Assert.Equal(
            TrainingSettingKeys.Length,
            await fixture.CountAsync("training_settings"));
    }

    [Fact]
    public async Task AddingThreeSamplesReportsTotalThree()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        for (var index = 0; index < 3; index++)
        {
            await fixture.Training.AddSampleAsync(TrainingSamples.Create($"sample-{index:D2}"));
        }

        var stats = await fixture.Training.GetStatisticsAsync();

        Assert.Equal(3, stats.TotalSamples);
        Assert.Equal(3, stats.ConfirmedSamples);
        Assert.Equal(0, stats.TotalEdits);
        Assert.Equal(3, (await fixture.Training.QuerySamplesAsync()).Count);
    }

    [Fact]
    public async Task ReaddingSameSampleIdOverwritesInsteadOfAccumulating()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-dup"));
        await fixture.Training.AddSampleAsync(
            TrainingSamples.Create("sample-dup", rawInput: "BA4BBB NJXW R6 5W"));

        var stats = await fixture.Training.GetStatisticsAsync();
        var sample = await fixture.Training.GetSampleAsync("sample-dup");

        Assert.Equal(1, stats.TotalSamples);
        Assert.Equal("BA4BBB NJXW R6 5W", sample!.RawInput);
    }

    [Fact]
    public async Task EditingASampleRaisesCorrectionCountersAndUpdatesFinalValue()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        for (var index = 0; index < 3; index++)
        {
            await fixture.Training.AddSampleAsync(TrainingSamples.Create($"sample-{index:D2}"));
        }

        var original = await fixture.Training.GetSampleAsync("sample-01");
        Assert.NotNull(original);
        var final = new Dictionary<string, string>(original!.Final, StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = "BA4NEW"
        };
        var edit = new TrainingFieldEdit(
            TrainingFieldNames.Callsign,
            original.Final[TrainingFieldNames.Callsign],
            "BA4NEW",
            TrainingEditOrigin.Manual,
            appliedAt: "2026-12-02T01:02:03Z");
        await fixture.Training.AddSampleAsync(
            original with { Final = final, Edits = [edit] });

        var stats = await fixture.Training.GetStatisticsAsync();
        var updated = await fixture.Training.GetSampleAsync("sample-01");

        Assert.Equal(3, stats.TotalSamples);
        Assert.Equal(1, stats.CorrectedSamples);
        Assert.Equal(1, stats.TotalEdits);
        Assert.Equal("BA4NEW", updated!.Final[TrainingFieldNames.Callsign]);
        Assert.Equal("callsign", updated.ChangedFields);
        Assert.Equal(1, updated.EditCount);
        Assert.Equal("BA4NEW", updated.Edits[0].NewValue);
        Assert.Equal(TrainingEditOrigin.Manual, updated.Edits[0].EditOrigin);
    }

    [Fact]
    public async Task ReplacingEditsDoesNotAccumulateStaleRows()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var sample = TrainingSamples.Create("sample-edit");
        await fixture.Training.AddSampleAsync(sample with
        {
            Edits = [new TrainingFieldEdit("callsign", "BA4AAA", "BA4BBB", TrainingEditOrigin.Manual)]
        });
        await fixture.Training.AddSampleAsync(sample with
        {
            Edits = [new TrainingFieldEdit("qth", "NJXW", "NJJY", TrainingEditOrigin.Manual)]
        });

        var stats = await fixture.Training.GetStatisticsAsync();
        var updated = await fixture.Training.GetSampleAsync("sample-edit");

        Assert.Equal(1, stats.TotalEdits);
        Assert.Equal(1, updated!.EditCount);
        Assert.Equal("qth", updated.Edits[0].Field);
    }

    [Fact]
    public async Task DeletingOneOfThreeSamplesLeavesTwo()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        for (var index = 0; index < 3; index++)
        {
            await fixture.Training.AddSampleAsync(TrainingSamples.Create($"sample-{index:D2}"));
        }

        Assert.True(await fixture.Training.DeleteSampleAsync("sample-01"));
        Assert.False(await fixture.Training.DeleteSampleAsync("sample-01"));

        var stats = await fixture.Training.GetStatisticsAsync();

        Assert.Equal(2, stats.TotalSamples);
        Assert.Null(await fixture.Training.GetSampleAsync("sample-01"));
    }

    [Fact]
    public async Task DeleteSampleAlsoDropsItsEditsAndQueueRow()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var sample = TrainingSamples.Create(
            "sample-cascade",
            edits: [new TrainingFieldEdit("callsign", "BA4AAA", "BA4BBB", TrainingEditOrigin.Manual)]);
        await fixture.Training.AddSampleAsync(sample);
        Assert.True(await fixture.Training.EnqueueForUploadAsync("sample-cascade"));

        Assert.True(await fixture.Training.DeleteSampleAsync("sample-cascade"));

        Assert.Equal(0, await fixture.CountAsync("training_sample_edits"));
        Assert.Equal(0, await fixture.CountAsync("training_upload_queue"));
    }

    [Fact]
    public async Task ClearSamplesZeroesTrainingTablesButKeepsSettingsAndCheckins()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var session = await fixture.CreateSessionAsync();
        await fixture.AddCheckinsAsync(session, 3);
        var fingerprintBefore = await fixture.CheckinFingerprintAsync();
        var checkinCountBefore = await fixture.CountAsync("checkins");

        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "sample-a",
            sessionId: session.Id,
            edits: [new TrainingFieldEdit("callsign", "BA4AAA", "BA4BBB", TrainingEditOrigin.Manual)]));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-b", sessionId: session.Id));
        await fixture.Training.EnqueueForUploadAsync("sample-a");
        // 匿名统计设置与训练样本同表：清空样本不得重置统计开关或安装 ID。
        await fixture.Training.SetSettingAsync("usage.analytics.enabled", "0");
        await fixture.Training.SetSettingAsync("usage.install_id", "install-kept-after-clear");

        var removed = await fixture.Training.ClearSamplesAsync();

        Assert.Equal(2, removed);
        Assert.Equal(0, await fixture.CountAsync("training_samples"));
        Assert.Equal(0, await fixture.CountAsync("training_sample_edits"));
        Assert.Equal(0, await fixture.CountAsync("training_upload_queue"));
        Assert.Equal(TrainingSettingKeys.Length, await fixture.CountAsync("training_settings"));
        Assert.Equal("false", await fixture.Training.GetSettingAsync("training.capture.enabled"));
        Assert.Equal("0", await fixture.Training.GetSettingAsync("usage.analytics.enabled"));
        Assert.Equal("install-kept-after-clear", await fixture.Training.GetSettingAsync("usage.install_id"));

        Assert.Equal(checkinCountBefore, await fixture.CountAsync("checkins"));
        Assert.Equal(fingerprintBefore, await fixture.CheckinFingerprintAsync());
        Assert.Equal(3, await fixture.Store.CountCheckinsAsync(session.Id));
    }

    [Fact]
    public async Task SampleWithoutRawInputStoresAndReadsBackEmptyRawInput()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "sample-manual",
            origin: TrainingOrigin.Manual,
            rawInputAvailable: false,
            rawInput: string.Empty));

        var sample = await fixture.Training.GetSampleAsync("sample-manual");

        Assert.NotNull(sample);
        Assert.False(sample!.RawInputAvailable);
        Assert.Equal(string.Empty, sample.RawInput);
        Assert.Equal(TrainingOrigin.Manual, sample.Origin);
    }

    [Fact]
    public async Task UnconfirmedSamplesAreExcludedFromQueriesByDefault()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-confirmed"));
        await fixture.Training.AddSampleAsync(
            TrainingSamples.Create("sample-unconfirmed", confirmed: false, confirmedAt: string.Empty));

        var defaultRows = await fixture.Training.QuerySamplesAsync(new TrainingSampleFilter());
        var withUnconfirmed = await fixture.Training.QuerySamplesAsync(
            new TrainingSampleFilter { IncludeUnconfirmed = true });

        Assert.Single(defaultRows);
        Assert.Equal("sample-confirmed", defaultRows[0].SampleId);
        Assert.Equal(2, withUnconfirmed.Count);
    }

    [Fact]
    public async Task SessionAndOriginFiltersSelectOnlyMatchingSamples()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "s10-rule", sessionId: 10, createdAt: "2026-12-01T08:00:00Z"));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "s10-manual", sessionId: 10, createdAt: "2026-12-01T08:01:00Z", origin: TrainingOrigin.Manual));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "s20-rule", sessionId: 20, createdAt: "2026-12-01T08:02:00Z"));

        var session20 = await fixture.Training.QuerySamplesAsync(new TrainingSampleFilter { SessionId = 20 });
        var manual = await fixture.Training.QuerySamplesAsync(
            new TrainingSampleFilter { Origin = TrainingOrigin.Manual });
        var session10Rule = await fixture.Training.QuerySamplesAsync(
            new TrainingSampleFilter { SessionId = 10, Origin = TrainingOrigin.Rule });
        var limited = await fixture.Training.QuerySamplesAsync(new TrainingSampleFilter { Limit = 2 });

        Assert.Equal(["s20-rule"], session20.Select(static sample => sample.SampleId));
        Assert.Equal(["s10-manual"], manual.Select(static sample => sample.SampleId));
        Assert.Equal(["s10-rule"], session10Rule.Select(static sample => sample.SampleId));
        Assert.Equal(["s10-rule", "s10-manual"], limited.Select(static sample => sample.SampleId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveLimitThrows(int limit)
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => fixture.Training.QuerySamplesAsync(new TrainingSampleFilter { Limit = limit }));
    }

    [Fact]
    public async Task SessionSummariesGroupSampleAndConfirmedCountsPerSession()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "a", sessionId: 10, createdAt: "2026-12-01T08:00:00Z"));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "b", sessionId: 10, createdAt: "2026-12-01T08:05:00Z", confirmed: false));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "c", sessionId: 20, createdAt: "2026-12-01T09:00:00Z"));

        var summaries = await fixture.Training.GetSessionSummariesAsync();

        Assert.Equal([20L, 10L], summaries.Select(static summary => summary.SessionId));
        var session10 = summaries.Single(static summary => summary.SessionId == 10);
        Assert.Equal(2, session10.SampleCount);
        Assert.Equal(1, session10.ConfirmedCount);
        Assert.Equal("2026-12-01T08:05:00Z", session10.LastCreatedAt);
    }

    [Fact]
    public async Task SettingsRoundTripAndUnknownKeyReturnsNull()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await fixture.Training.SetSettingAsync("training.capture.enabled", "1");
        await fixture.Training.SetSettingAsync("training.contribution.endpoint", "https://example.workers.dev/");

        Assert.Equal("1", await fixture.Training.GetSettingAsync("training.capture.enabled"));
        Assert.Equal(
            "https://example.workers.dev/",
            await fixture.Training.GetSettingAsync("training.contribution.endpoint"));
        Assert.Null(await fixture.Training.GetSettingAsync("training.unknown.key"));
        Assert.Equal(TrainingSettingKeys.Length, await fixture.CountAsync("training_settings"));
    }

    [Fact]
    public async Task StatisticsCountOriginsChannelsAndUploadStates()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("rule-kb"));
        await fixture.Training.AddSampleAsync(TrainingSamples.Create(
            "manual-speech", origin: TrainingOrigin.Manual, inputChannel: TrainingInputChannel.Speech));
        await fixture.Training.EnqueueForUploadAsync("rule-kb");

        var stats = await fixture.Training.GetStatisticsAsync();

        Assert.Equal(1, stats.ByOrigin[TrainingOrigin.Rule]);
        Assert.Equal(1, stats.ByOrigin[TrainingOrigin.Manual]);
        Assert.False(stats.ByOrigin.ContainsKey(TrainingOrigin.New));
        Assert.Equal(1, stats.ByInputChannel[TrainingInputChannel.Keyboard]);
        Assert.Equal(1, stats.ByInputChannel[TrainingInputChannel.Speech]);
        Assert.Equal(1, stats.ByUploadState[TrainingUploadState.Queued]);
        Assert.Equal(1, stats.ByUploadState[TrainingUploadState.NotQueued]);
    }
}
