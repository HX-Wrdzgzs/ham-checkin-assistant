using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 上传队列（契约 §5）。合法迁移只由 <see cref="TrainingUploadPolicy"/> 判定，
/// 非法迁移抛 <see cref="InvalidOperationException"/>，绝不静默纠正。
/// 这里只管本地状态与本机时间，不碰网络——上传循环由调用方驱动。
/// </summary>
public sealed partial class TrainingDataStore
{
    /// <summary>
    /// 把一个已确认样本放进上传队列（not_queued → queued）。
    /// 已存在队列行时返回 false 且不修改任何状态，便于管理页「全部加入队列」重复点击。
    /// 前置条件里的「贡献已开启 / endpoint 非空 / consent 非空 / 过隐私筛选」由调用方判定。
    /// </summary>
    public async Task<bool> EnqueueForUploadAsync(
        string sampleId,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);
        var now = TrainingTimestamps.FormatUtc(nowUtc ?? DateTimeOffset.UtcNow);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            bool confirmed;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT confirmed FROM training_samples WHERE id = $id";
                read.Parameters.AddWithValue("$id", sampleId);
                var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is null or DBNull)
                {
                    throw new KeyNotFoundException($"训练样本 {sampleId} 不存在。");
                }

                confirmed = Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0;
            }

            if (!confirmed)
            {
                throw new InvalidOperationException(
                    $"训练样本 {sampleId} 尚未确认，不得进入上传队列（契约 §5 前置条件）。");
            }

            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT state FROM training_upload_queue WHERE sample_id = $id";
                read.Parameters.AddWithValue("$id", sampleId);
                var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is not null and not DBNull)
                {
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    return false;
                }
            }

            TrainingUploadPolicy.Ensure(TrainingUploadState.NotQueued, TrainingUploadState.Queued);
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO training_upload_queue(
                        sample_id, state, attempts, next_attempt_at, batch_id, server_sample_id,
                        last_error_code, last_error, last_attempt_at, created_at, updated_at)
                    VALUES($id, 'queued', 0, '', '', '', '', '', '', $now, $now)
                    """;
                insert.Parameters.AddWithValue("$id", sampleId);
                insert.Parameters.AddWithValue("$now", now);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 取一批待上传样本并把它们推进到 uploading（queued → uploading；
    /// 到期的 retry_wait 先回 queued 再进 uploading，attempts 在这里 +1）。
    /// </summary>
    public async Task<IReadOnlyList<TrainingUploadClaim>> ClaimUploadBatchAsync(
        int maxCount,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (maxCount is < 1 or > 50)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCount), maxCount, "单批上限 50 条（契约 §4）。");
        }

        var now = TrainingTimestamps.FormatUtc(nowUtc ?? DateTimeOffset.UtcNow);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var due = new List<(string SampleId, TrainingUploadState State, int Attempts)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT sample_id, state, attempts
                    FROM training_upload_queue
                    WHERE state = 'queued' OR (state = 'retry_wait' AND next_attempt_at <= $now)
                    ORDER BY next_attempt_at ASC, created_at ASC
                    LIMIT $limit
                    """;
                select.Parameters.AddWithValue("$now", now);
                select.Parameters.AddWithValue("$limit", maxCount);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    due.Add((
                        reader.GetString(0),
                        TrainingEnumText.ParseUploadState(reader.GetString(1)),
                        reader.GetInt32(2)));
                }
            }

            var claimedAttempts = new List<int>(due.Count);
            foreach (var item in due)
            {
                if (item.State == TrainingUploadState.RetryWait)
                {
                    TrainingUploadPolicy.Ensure(TrainingUploadState.RetryWait, TrainingUploadState.Queued);
                }

                TrainingUploadPolicy.Ensure(TrainingUploadState.Queued, TrainingUploadState.Uploading);
                var attempts = item.Attempts + 1;
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE training_upload_queue
                    SET state = 'uploading', attempts = $attempts, last_attempt_at = $now, updated_at = $now
                    WHERE sample_id = $id
                    """;
                update.Parameters.AddWithValue("$attempts", attempts);
                update.Parameters.AddWithValue("$now", now);
                update.Parameters.AddWithValue("$id", item.SampleId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                claimedAttempts.Add(attempts);
            }

            if (due.Count == 0)
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return Array.Empty<TrainingUploadClaim>();
            }

            var samples = await ReadSamplesAsync(
                    connection,
                    $" WHERE id IN ({BuildIdList(due.Select(item => item.SampleId).ToArray())})",
                    command =>
                    {
                        for (var index = 0; index < due.Count; index++)
                        {
                            command.Parameters.AddWithValue($"$claim{index}", due[index].SampleId);
                        }
                    },
                    " ORDER BY created_at ASC, id ASC",
                    transaction,
                    cancellationToken)
                .ConfigureAwait(false);
            var byId = samples.ToDictionary(sample => sample.SampleId, StringComparer.Ordinal);
            var claims = new List<TrainingUploadClaim>(due.Count);
            for (var index = 0; index < due.Count; index++)
            {
                var sampleId = due[index].SampleId;
                if (!byId.TryGetValue(sampleId, out var sample))
                {
                    throw new InvalidDataException($"上传队列引用了不存在的训练样本 {sampleId}。");
                }

                claims.Add(new TrainingUploadClaim(sample, claimedAttempts[index]));
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return claims;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 记一条服务端结论：uploading → accepted/duplicate/rejected/blocked；
    /// 可重试错误 → retry_wait，尝试次数用尽则 retry_wait → failed；
    /// 已入库样本被审核判为 sampled_out 时 accepted/duplicate → rejected。
    /// 返回落库后的状态。
    /// </summary>
    public async Task<TrainingUploadState> ApplyUploadResultAsync(
        TrainingUploadOutcome outcome,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Status is not (
            TrainingUploadState.Accepted
            or TrainingUploadState.Duplicate
            or TrainingUploadState.Rejected
            or TrainingUploadState.Blocked
            or TrainingUploadState.RetryWait))
        {
            throw new ArgumentException(
                $"上传结论只能取 accepted/duplicate/rejected/blocked/retry_wait，收到 {outcome.Status}。",
                nameof(outcome));
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var nowText = TrainingTimestamps.FormatUtc(now);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            TrainingUploadState current;
            int attempts;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT state, attempts FROM training_upload_queue WHERE sample_id = $id";
                read.Parameters.AddWithValue("$id", outcome.SampleId);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new KeyNotFoundException($"训练样本 {outcome.SampleId} 不在上传队列中。");
                }

                current = TrainingEnumText.ParseUploadState(reader.GetString(0));
                attempts = reader.GetInt32(1);
            }

            var target = outcome.Status;
            string nextAttemptAt = string.Empty;
            TrainingUploadPolicy.Ensure(current, target);
            if (target == TrainingUploadState.RetryWait)
            {
                if (attempts >= TrainingUploadPolicy.MaxAttempts)
                {
                    TrainingUploadPolicy.Ensure(TrainingUploadState.RetryWait, TrainingUploadState.Failed);
                    target = TrainingUploadState.Failed;
                }
                else
                {
                    nextAttemptAt = TrainingTimestamps.FormatUtc(
                        now + TrainingUploadBackoff.NextDelay(attempts, TrainingUploadBackoff.NextJitter()));
                }
            }

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE training_upload_queue
                    SET state = $state,
                        next_attempt_at = $nextAttemptAt,
                        server_sample_id = CASE WHEN $serverSampleId = '' THEN server_sample_id ELSE $serverSampleId END,
                        last_error_code = $errorCode,
                        last_error = $error,
                        updated_at = $now
                    WHERE sample_id = $id
                    """;
                update.Parameters.AddWithValue("$state", TrainingEnumText.Format(target));
                update.Parameters.AddWithValue("$nextAttemptAt", nextAttemptAt);
                update.Parameters.AddWithValue("$serverSampleId", outcome.ServerSampleId ?? string.Empty);
                update.Parameters.AddWithValue("$errorCode", outcome.ErrorCode ?? string.Empty);
                update.Parameters.AddWithValue("$error", outcome.Error ?? string.Empty);
                update.Parameters.AddWithValue("$now", nowText);
                update.Parameters.AddWithValue("$id", outcome.SampleId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return target;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 启动时清理崩溃残留：uploading 超过 120 秒无回执 → retry_wait（用尽则 failed）。
    /// attempts 在 claim 时已 +1，所以这里不再叠加，否则同一次尝试会被算两次、8 次上限提前用完。
    /// </summary>
    public async Task<int> RecoverStaleUploadsAsync(
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cutoff = TrainingTimestamps.FormatUtc(now - TrainingUploadPolicy.StaleUploadTimeout);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var stale = new List<(string SampleId, int Attempts)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT sample_id, attempts FROM training_upload_queue
                    WHERE state = 'uploading' AND last_attempt_at < $cutoff
                    ORDER BY last_attempt_at ASC
                    """;
                select.Parameters.AddWithValue("$cutoff", cutoff);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    stale.Add((reader.GetString(0), reader.GetInt32(1)));
                }
            }

            foreach (var item in stale)
            {
                TrainingUploadPolicy.Ensure(TrainingUploadState.Uploading, TrainingUploadState.RetryWait);
                var target = TrainingUploadState.RetryWait;
                var nextAttemptAt = TrainingTimestamps.FormatUtc(
                    now + TrainingUploadBackoff.NextDelay(item.Attempts, TrainingUploadBackoff.NextJitter()));
                if (item.Attempts >= TrainingUploadPolicy.MaxAttempts)
                {
                    TrainingUploadPolicy.Ensure(TrainingUploadState.RetryWait, TrainingUploadState.Failed);
                    target = TrainingUploadState.Failed;
                    nextAttemptAt = string.Empty;
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE training_upload_queue
                    SET state = $state, next_attempt_at = $nextAttemptAt,
                        last_error_code = 'UPLOAD_INTERRUPTED',
                        last_error = '上传中断超时，已退回重试队列。',
                        updated_at = $now
                    WHERE sample_id = $id
                    """;
                update.Parameters.AddWithValue("$state", TrainingEnumText.Format(target));
                update.Parameters.AddWithValue("$nextAttemptAt", nextAttemptAt);
                update.Parameters.AddWithValue("$now", TrainingTimestamps.FormatUtc(now));
                update.Parameters.AddWithValue("$id", item.SampleId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return stale.Count;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 用户撤回一条样本。已入服务端的（accepted/duplicate）由调用方先调 withdraw 接口，
    /// 这里只落本地状态；uploading/blocked/未排队不可撤回（契约 §5），会抛异常。
    /// 已撤回的重复点击返回 false。
    /// </summary>
    public async Task<bool> WithdrawAsync(
        string sampleId,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            TrainingUploadState current;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT state FROM training_upload_queue WHERE sample_id = $id";
                read.Parameters.AddWithValue("$id", sampleId);
                var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is null or DBNull)
                {
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    return false;
                }

                current = TrainingEnumText.ParseUploadState(
                    Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            if (current == TrainingUploadState.Withdrawn)
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }

            TrainingUploadPolicy.Ensure(current, TrainingUploadState.Withdrawn);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE training_upload_queue
                    SET state = 'withdrawn', next_attempt_at = '', updated_at = $now
                    WHERE sample_id = $id
                    """;
                update.Parameters.AddWithValue("$now", TrainingTimestamps.FormatUtc(nowUtc ?? DateTimeOffset.UtcNow));
                update.Parameters.AddWithValue("$id", sampleId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 用户关闭贡献：pending 态（queued/uploading/retry_wait）的行直接删除 = not_queued，
    /// 不调服务端；终态行保留，供审计与撤回。返回删掉的行数。
    /// </summary>
    public async Task<int> PauseContributionAsync(CancellationToken cancellationToken = default)
    {
        var pendingStates = string.Join(
            ", ", TrainingUploadPolicy.PendingStates.Select(state => $"'{TrainingEnumText.Format(state)}'"));

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText =
                    $"SELECT DISTINCT state FROM training_upload_queue WHERE state IN ({pendingStates})";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    TrainingUploadPolicy.Ensure(
                        TrainingEnumText.ParseUploadState(reader.GetString(0)),
                        TrainingUploadState.NotQueued);
                }
            }

            int deleted;
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText =
                    $"DELETE FROM training_upload_queue WHERE state IN ({pendingStates})";
                deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 读一条队列行（主键等值查询）。返回 null 表示「从未入队」，不是「已撤回」——
    /// 已撤回的行仍然存在且状态为 withdrawn。
    /// </summary>
    public async Task<TrainingUploadRecord?> GetUploadRecordAsync(
        string sampleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT state, server_sample_id, attempts, last_error, next_attempt_at, last_error_code
            FROM training_upload_queue WHERE sample_id = $id
            """;
        command.Parameters.AddWithValue("$id", sampleId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // 契约把诊断拆成 last_error_code / last_error 两列；界面只需要一条可读原因，
        // 所以自由文本为空时回落到错误码（否则「限流」这类只有码的失败会显示空白）。
        var lastError = reader.GetString(3);
        if (lastError.Length == 0)
        {
            lastError = reader.GetString(5);
        }

        return new TrainingUploadRecord(
            sampleId,
            TrainingEnumText.ParseUploadState(reader.GetString(0)),
            reader.GetString(1),
            reader.GetInt32(2),
            lastError,
            reader.GetString(4));
    }

    /// <summary>
    /// 把 failed 拉回队列（failed → queued，attempts 归零、清错误与下次时间），供「重试全部」。
    /// 其它状态一律返回 false 而不抛；只走状态机已有的 failed→queued 合法边，blocked/withdrawn 拉不回来。
    /// </summary>
    public async Task<bool> RequeueFailedAsync(
        string sampleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            TrainingUploadState current;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT state FROM training_upload_queue WHERE sample_id = $id";
                read.Parameters.AddWithValue("$id", sampleId);
                var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is null or DBNull)
                {
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    return false;
                }

                current = TrainingEnumText.ParseUploadState(
                    Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            if (current != TrainingUploadState.Failed)
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }

            TrainingUploadPolicy.Ensure(TrainingUploadState.Failed, TrainingUploadState.Queued);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE training_upload_queue
                    SET state = 'queued', attempts = 0, next_attempt_at = '',
                        last_error_code = '', last_error = '', updated_at = $now
                    WHERE sample_id = $id
                    """;
                update.Parameters.AddWithValue(
                    "$now", TrainingTimestamps.FormatUtc(DateTimeOffset.UtcNow));
                update.Parameters.AddWithValue("$id", sampleId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static string BuildIdList(string[] sampleIds)
    {
        var names = new string[sampleIds.Length];
        for (var index = 0; index < sampleIds.Length; index++)
        {
            names[index] = $"$claim{index}";
        }

        return string.Join(", ", names);
    }
}
