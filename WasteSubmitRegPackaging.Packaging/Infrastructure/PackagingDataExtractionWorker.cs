using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Application.Commands.ExtractPackagingData;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Writes the rows of submitted files, in the background. Its work is every cycle that is submitted and has no
/// <c>data_extracted_at</c>: nothing else is queued, so a restart loses nothing. It takes the oldest, runs
/// <see cref="ExtractPackagingDataCommand"/> for it, and carries on until there are none, then waits.
///
/// A try that fails is counted on the cycle, and a cycle that has failed <see cref="MaxAttempts"/> times is left
/// alone: its file can't be read, and someone has to look at it. Several instances can run this: a cycle one of
/// them is working on is locked, and the others skip it.
/// </summary>
internal sealed partial class PackagingDataExtractionWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<PackagingOptions> options,
    TimeProvider timeProvider,
    ILogger<PackagingDataExtractionWorker> logger) : BackgroundService
{
    internal const int MaxAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DataExtractionEnabled)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.DataExtractionPollSeconds), timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (await ExtractNextAsync(stoppingToken))
                {
                }
            }
            // Not "is not OperationCanceledException": a timeout is one too, and must not end the worker.
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogPollFailed(exception);
            }
        }
    }

    /// <summary>Extracts the oldest cycle waiting, if there is one. False when there was nothing to do.</summary>
    internal async Task<bool> ExtractNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PackagingDbContext>();

        // The lock is let go as soon as the query ends; SKIP LOCKED is here to pass over a cycle another instance is
        // working on.
        var waiting = await dbContext.Database.SqlQuery<CycleToExtract>($"""
            SELECT c.id, c.packaging_submission_id
            FROM pkg_submission_cycle c
            WHERE c.submitted_at IS NOT NULL AND c.data_extracted_at IS NULL AND c.data_extract_attempts < {MaxAttempts}
            ORDER BY c.submitted_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        if (waiting is not [var cycle])
            return false;

        try
        {
            var handler = scope.ServiceProvider
                .GetRequiredService<ICommandHandler<ExtractPackagingDataCommand, ExtractPackagingDataResult>>();
            var result = await handler.HandleAsync(
                new ExtractPackagingDataCommand(new PackagingSubmissionId(cycle.PackagingSubmissionId), cycle.Id),
                cancellationToken);

            if (result.IsSuccess)
            {
                if (result.Value.RowCount is { } rowCount)
                    LogExtracted(cycle.PackagingSubmissionId, cycle.Id, rowCount);
                return true;
            }

            LogExtractionRefused(cycle.PackagingSubmissionId, cycle.Id, result.Error.Code);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogExtractionFailed(exception, cycle.PackagingSubmissionId, cycle.Id);
        }

        await CountAttemptAsync(cycle.Id, cancellationToken);
        return true;
    }

    /// <summary>In a scope of its own: the failed try's DbContext isn't used again.</summary>
    private async Task CountAttemptAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PackagingDbContext>();

        await dbContext.Database.ExecuteSqlAsync(
            $"UPDATE pkg_submission_cycle SET data_extract_attempts = data_extract_attempts + 1 WHERE id = {cycleId}",
            cancellationToken);
    }

    private sealed class CycleToExtract
    {
        public Guid Id { get; init; }
        public Guid PackagingSubmissionId { get; init; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote {RowCount} packaging data rows for submission {PackagingSubmissionId}, cycle {CycleId}")]
    private partial void LogExtracted(Guid packagingSubmissionId, Guid cycleId, int rowCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Packaging data for submission {PackagingSubmissionId}, cycle {CycleId} was not written: {ErrorCode}")]
    private partial void LogExtractionRefused(Guid packagingSubmissionId, Guid cycleId, string errorCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Writing packaging data for submission {PackagingSubmissionId}, cycle {CycleId} failed")]
    private partial void LogExtractionFailed(Exception exception, Guid packagingSubmissionId, Guid cycleId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Looking for packaging data to write failed")]
    private partial void LogPollFailed(Exception exception);
}
