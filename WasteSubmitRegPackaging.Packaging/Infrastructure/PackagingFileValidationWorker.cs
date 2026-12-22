using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Application.Commands.ValidatePackagingFile;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Validates uploaded files, in the background, so the uploader's callback is answered at once however long a file
/// takes. Its work is every file that is <c>Validating</c>: nothing else is queued, so a restart loses nothing.
///
/// A try that fails is counted on the file, which is given up after <see cref="SubmissionFile.MaxValidationAttempts"/>.
/// Files that have failed go behind those that haven't. Several instances can run this: a file one of them is
/// validating is locked, and the others skip it.
///
/// It has no off switch, as <see cref="PackagingDataExtractionWorker"/> has: without it no upload could finish.
/// </summary>
internal sealed partial class PackagingFileValidationWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<PackagingOptions> options,
    TimeProvider timeProvider,
    ILogger<PackagingFileValidationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.ValidationPollSeconds), timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (await ValidateNextAsync(stoppingToken))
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

    /// <summary>
    /// Validates the next file waiting, if there is one. False when there was nothing to do, or the try failed: the
    /// next one is then left until the next poll.
    /// </summary>
    internal async Task<bool> ValidateNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PackagingDbContext>();

        // The lock is let go as soon as the query ends; SKIP LOCKED is here to pass over a file another instance is
        // validating.
        var waiting = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT f.id AS "Value"
            FROM pkg_submission_file f
            WHERE f.status = 'Validating'
            ORDER BY f.validation_attempts, f.scanned_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        if (waiting is not [var fileId])
            return false;

        try
        {
            var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<ValidatePackagingFileCommand, ValidatePackagingFileResult>>();
            var result = await handler.HandleAsync(new ValidatePackagingFileCommand(fileId), cancellationToken);

            if (result.IsSuccess)
            {
                if (result.Value.Check is { } check)
                    LogValidated(fileId, check.ErrorCount, check.WarningCount);
                return true;
            }

            LogValidationRefused(fileId, result.Error.Code);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogValidationFailed(exception, fileId);
        }

        await CountFailedAttemptAsync(fileId, cancellationToken);
        return false;
    }

    /// <summary>In a scope of its own: the failed try's DbContext isn't used again.</summary>
    private async Task CountFailedAttemptAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PackagingDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IPackagingSubmissionRepository>();

        // Counted under the file's row lock, as validation is. Without it, another instance could validate the file
        // between the read and the save here, and this would overwrite its result. No row: another instance has it.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var stillWaiting = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT f.id AS "Value"
            FROM pkg_submission_file f
            WHERE f.id = {fileId} AND f.status = 'Validating'
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        if (stillWaiting.Count == 0)
            return;

        var submission = await repository.GetByFileIdAsync(fileId, cancellationToken);
        var file = submission?.Files.SingleOrDefault(f => f.Id == fileId);
        if (submission is null || file is null || submission.RecordFileValidationFailed(file).IsFailure)
            return;

        var saved = await repository.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
            return;

        await transaction.CommitAsync(cancellationToken);

        if (file.Status == PackagingFileStatus.Rejected)
            LogGivenUp(fileId, file.ValidationAttempts);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Validated packaging file {FileId}: {ErrorCount} errors, {WarningCount} warnings")]
    private partial void LogValidated(Guid fileId, int errorCount, int warningCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Packaging file {FileId} was not validated: {ErrorCode}")]
    private partial void LogValidationRefused(Guid fileId, string errorCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Validating packaging file {FileId} failed")]
    private partial void LogValidationFailed(Exception exception, Guid fileId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Packaging file {FileId} could not be validated in {Attempts} tries, so the user has to upload it again")]
    private partial void LogGivenUp(Guid fileId, int attempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "Looking for packaging files to validate failed")]
    private partial void LogPollFailed(Exception exception);
}
