using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.Tests;

/// <summary>
/// 上传队列状态机（契约 §4/§5）：合法迁移白名单、非法迁移抛异常、退避与崩溃残留回收、
/// 关闭贡献只清 pending、撤回规则。全部走真实 SQLite，不触网。
/// </summary>
public sealed class TrainingUploadQueueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EnqueueRejectsUnconfirmedSample()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(
            TrainingSamples.Create("sample-unconfirmed", confirmed: false, confirmedAt: string.Empty));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Training.EnqueueForUploadAsync("sample-unconfirmed"));

        Assert.Contains("尚未确认", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, await fixture.CountAsync("training_upload_queue"));
    }

    [Fact]
    public async Task EnqueueUnknownSampleThrowsKeyNotFound()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => fixture.Training.EnqueueForUploadAsync("missing-sample"));
    }

    [Fact]
    public async Task EnqueueTwiceReturnsFalseAndKeepsSingleQueuedRow()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));

        Assert.True(await fixture.Training.EnqueueForUploadAsync("sample-a", Now));
        Assert.False(await fixture.Training.EnqueueForUploadAsync("sample-a", Now));

        Assert.Equal(1, await fixture.CountAsync("training_upload_queue"));
        Assert.Equal("queued", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task ClaimMovesQueuedSamplesToUploadingAndCountsOneAttempt()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        for (var index = 0; index < 3; index++)
        {
            var id = $"sample-{index:D2}";
            await fixture.Training.AddSampleAsync(TrainingSamples.Create(id));
            Assert.True(await fixture.Training.EnqueueForUploadAsync(id, Now));
        }

        var firstBatch = await fixture.Training.ClaimUploadBatchAsync(2, Now);
        var secondBatch = await fixture.Training.ClaimUploadBatchAsync(2, Now);

        Assert.Equal(2, firstBatch.Count);
        Assert.Single(secondBatch);
        Assert.All(firstBatch.Concat(secondBatch), static claim => Assert.Equal(1, claim.Attempts));
        Assert.Equal("uploading", await QueueStateAsync(fixture, "sample-00"));
        Assert.Equal(3, await fixture.CountAsync("training_upload_queue"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task ClaimBatchSizeOutsideContractThrows(int maxCount)
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => fixture.Training.ClaimUploadBatchAsync(maxCount, Now));
    }

    [Fact]
    public async Task WithdrawFromUploadingIsIllegalAndChangesNothing()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Training.WithdrawAsync("sample-a", Now));

        Assert.Contains("非法迁移", failure.Message, StringComparison.Ordinal);
        Assert.Equal("uploading", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task WithdrawIsAllowedFromQueuedAndIsIdempotent()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);

        Assert.True(await fixture.Training.WithdrawAsync("sample-a", Now));
        Assert.False(await fixture.Training.WithdrawAsync("sample-a", Now));
        Assert.Equal("withdrawn", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task DuplicateOutcomeAcceptsEmptyServerSampleId()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);

        var state = await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("sample-a", TrainingUploadState.Duplicate), Now);

        Assert.Equal(TrainingUploadState.Duplicate, state);
        Assert.Equal("duplicate", await QueueStateAsync(fixture, "sample-a"));
        Assert.Equal(
            string.Empty,
            await fixture.ScalarAsync(
                "SELECT server_sample_id FROM training_upload_queue WHERE sample_id = 'sample-a'"));
    }

    [Fact]
    public async Task PauseContributionClearsPendingRowsAndKeepsTerminalStates()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        foreach (var id in new[] { "accepted", "rejected", "uploading" })
        {
            await fixture.Training.AddSampleAsync(TrainingSamples.Create(id));
            Assert.True(await fixture.Training.EnqueueForUploadAsync(id, Now));
        }

        var claims = await fixture.Training.ClaimUploadBatchAsync(50, Now);
        Assert.Equal(3, claims.Count);
        await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("accepted", TrainingUploadState.Accepted, "srv-1"), Now);
        await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("rejected", TrainingUploadState.Rejected, ErrorCode: "INVALID"), Now);

        var deleted = await fixture.Training.PauseContributionAsync();

        Assert.Equal(1, deleted);
        Assert.Equal("accepted", await QueueStateAsync(fixture, "accepted"));
        Assert.Equal("rejected", await QueueStateAsync(fixture, "rejected"));
        Assert.Equal(
            string.Empty,
            await fixture.ScalarAsync(
                "SELECT state FROM training_upload_queue WHERE sample_id = 'uploading'"));
        Assert.Equal(3, (await fixture.Training.GetStatisticsAsync()).TotalSamples);
    }

    [Fact]
    public async Task RetryWaitIsNotClaimableBeforeItsDueTime()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);

        var state = await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("sample-a", TrainingUploadState.RetryWait, ErrorCode: "HTTP_429"), Now);

        Assert.Equal(TrainingUploadState.RetryWait, state);
        Assert.Empty(await fixture.Training.ClaimUploadBatchAsync(50, Now));
        var retried = await fixture.Training.ClaimUploadBatchAsync(50, Now.AddMinutes(5));
        Assert.Single(retried);
        Assert.Equal(2, retried[0].Attempts);
        Assert.Empty(await fixture.Training.ClaimUploadBatchAsync(50, Now.AddMinutes(10)));
    }

    [Fact]
    public async Task RecoverStaleUploadsReturnsInterruptedRowToRetryWait()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);

        var recovered = await fixture.Training.RecoverStaleUploadsAsync(Now.AddMinutes(5));

        Assert.Equal(1, recovered);
        Assert.Equal("retry_wait", await QueueStateAsync(fixture, "sample-a"));
        Assert.Equal(
            "UPLOAD_INTERRUPTED",
            await fixture.ScalarAsync(
                "SELECT last_error_code FROM training_upload_queue WHERE sample_id = 'sample-a'"));
        Assert.Equal(0, await fixture.Training.RecoverStaleUploadsAsync(Now.AddMinutes(6)));
    }

    [Fact]
    public async Task RecoverStaleUploadsIgnoresFreshUploadingRow()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);

        var recovered = await fixture.Training.RecoverStaleUploadsAsync(Now.AddSeconds(30));

        Assert.Equal(0, recovered);
        Assert.Equal("uploading", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task ApplyingResultToUnqueuedSampleThrowsKeyNotFound()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => fixture.Training.ApplyUploadResultAsync(
                new TrainingUploadOutcome("sample-a", TrainingUploadState.Accepted, "srv-1"), Now));
    }

    [Fact]
    public async Task OutcomeWithNonResultStatusIsRejectedAsArgument()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Training.ApplyUploadResultAsync(
                new TrainingUploadOutcome("sample-a", TrainingUploadState.Queued), Now));
    }

    [Fact]
    public async Task ExhaustedAttemptsTurnRetryWaitIntoFailed()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);

        var clock = Now;
        var state = TrainingUploadState.Queued;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            clock = clock.AddMinutes(10);
            Assert.Single(await fixture.Training.ClaimUploadBatchAsync(50, clock));
            state = await fixture.Training.ApplyUploadResultAsync(
                new TrainingUploadOutcome("sample-a", TrainingUploadState.RetryWait, ErrorCode: "HTTP_503"),
                clock);
        }

        Assert.Equal(TrainingUploadState.Failed, state);
        Assert.Equal("failed", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task RequeueFailedResetsStateAttemptsAndErrors()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await DriveToFailedAsync(fixture, "sample-a");
        Assert.Equal("failed", await QueueStateAsync(fixture, "sample-a"));

        Assert.True(await fixture.Training.RequeueFailedAsync("sample-a"));

        var record = await fixture.Training.GetUploadRecordAsync("sample-a");
        Assert.NotNull(record);
        Assert.Equal(TrainingUploadState.Queued, record!.State);
        Assert.Equal(0, record.Attempts);
        Assert.Equal(string.Empty, record.LastError);
        Assert.Equal(string.Empty, record.NextAttemptAt);
        Assert.Equal(
            string.Empty,
            await fixture.ScalarAsync(
                "SELECT last_error_code FROM training_upload_queue WHERE sample_id = 'sample-a'"));

        var claims = await fixture.Training.ClaimUploadBatchAsync(50, Now.AddMinutes(30));
        Assert.Single(claims);
        Assert.Equal(1, claims[0].Attempts);
        Assert.False(await fixture.Training.RequeueFailedAsync("sample-a"));
    }

    [Fact]
    public async Task RequeueFailedReturnsFalseForQueuedRow()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);

        Assert.False(await fixture.Training.RequeueFailedAsync("sample-a"));
        Assert.Equal("queued", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task RequeueFailedReturnsFalseForWithdrawnRow()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        Assert.True(await fixture.Training.WithdrawAsync("sample-a", Now));

        Assert.False(await fixture.Training.RequeueFailedAsync("sample-a"));
        Assert.Equal("withdrawn", await QueueStateAsync(fixture, "sample-a"));
    }

    [Fact]
    public async Task RequeueFailedReturnsFalseWhenSampleNeverEnteredTheQueue()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));

        Assert.False(await fixture.Training.RequeueFailedAsync("sample-a"));
        Assert.Null(await fixture.Training.GetUploadRecordAsync("sample-a"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RequeueFailedRejectsBlankSampleId(string sampleId)
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Training.RequeueFailedAsync(sampleId));
    }

    [Fact]
    public async Task GetUploadRecordExposesStateServerIdAttemptsAndErrorCode()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);
        await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("sample-a", TrainingUploadState.Accepted, "srv-9"), Now);

        var record = await fixture.Training.GetUploadRecordAsync("sample-a");

        Assert.NotNull(record);
        Assert.Equal("sample-a", record!.SampleId);
        Assert.Equal(TrainingUploadState.Accepted, record.State);
        Assert.Equal("srv-9", record.ServerSampleId);
        Assert.Equal(1, record.Attempts);
        Assert.Equal(string.Empty, record.LastError);
    }

    [Fact]
    public async Task GetUploadRecordFallsBackToErrorCodeWhenFreeTextIsEmpty()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.AddSampleAsync(TrainingSamples.Create("sample-a"));
        await fixture.Training.EnqueueForUploadAsync("sample-a", Now);
        await fixture.Training.ClaimUploadBatchAsync(50, Now);
        await fixture.Training.ApplyUploadResultAsync(
            new TrainingUploadOutcome("sample-a", TrainingUploadState.RetryWait, ErrorCode: "HTTP_429"), Now);

        var record = await fixture.Training.GetUploadRecordAsync("sample-a");

        Assert.Equal(TrainingUploadState.RetryWait, record!.State);
        Assert.Equal("HTTP_429", record.LastError);
    }

    private static async Task DriveToFailedAsync(TrainingTestDatabase fixture, string sampleId)
    {
        var clock = Now;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            clock = clock.AddMinutes(10);
            Assert.Single(await fixture.Training.ClaimUploadBatchAsync(50, clock));
            await fixture.Training.ApplyUploadResultAsync(
                new TrainingUploadOutcome(sampleId, TrainingUploadState.RetryWait, ErrorCode: "HTTP_503"),
                clock);
        }

        Assert.Equal("failed", await QueueStateAsync(fixture, sampleId));
    }

    private static Task<string> QueueStateAsync(TrainingTestDatabase fixture, string sampleId) =>
        fixture.ScalarAsync($"SELECT state FROM training_upload_queue WHERE sample_id = '{sampleId}'");
}
