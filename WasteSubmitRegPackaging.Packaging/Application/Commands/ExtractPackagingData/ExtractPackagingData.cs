using Microsoft.EntityFrameworkCore;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.ExtractPackagingData;

/// <param name="CycleId">The cycle whose submitted file is read. Not always the current cycle: a later one may have opened.</param>
internal sealed record ExtractPackagingDataCommand(PackagingSubmissionId PackagingSubmissionId, Guid CycleId)
    : ICommand<ExtractPackagingDataResult>;

/// <param name="RowCount">The rows written. Null when there was nothing to do: they were already written, or another instance is writing them.</param>
internal sealed record ExtractPackagingDataResult(int? RowCount);

/// <summary>
/// Writes the rows of a cycle's submitted file to <c>pkg_packaging_data_row</c>, and records on the cycle that it is
/// done. It runs after the submission, apart from it, because a file can be large: <c>PackagingDataExtractionWorker</c>
/// calls it for each cycle that is submitted and not yet extracted. It has no endpoint.
///
/// The rows and the cycle's <c>data_extracted_at</c> are saved in one transaction, so a file's rows are all there or
/// none are. The cycle's row is locked for that time, so two instances can't write the same file's rows together.
/// Running it again for a cycle already done changes nothing.
/// </summary>
internal sealed class ExtractPackagingDataHandler(
    PackagingDbContext dbContext,
    IPackagingSubmissionRepository repository,
    IPackagingFileStore fileStore,
    IPackagingDataRowWriter rowWriter,
    TimeProvider timeProvider)
    : ICommandHandler<ExtractPackagingDataCommand, ExtractPackagingDataResult>
{
    public async Task<Result<ExtractPackagingDataResult>> HandleAsync(
        ExtractPackagingDataCommand command, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // SKIP LOCKED: if another instance holds the cycle, it is writing the rows, so leave it to it.
        var toExtract = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT c.id AS "Value"
            FROM pkg_submission_cycle c
            WHERE c.id = {command.CycleId} AND c.submitted_at IS NOT NULL AND c.data_extracted_at IS NULL
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        if (toExtract.Count == 0)
            return new ExtractPackagingDataResult(RowCount: null);

        var submission = await repository.GetAsync(command.PackagingSubmissionId, cancellationToken);
        var cycle = submission?.Cycles.SingleOrDefault(c => c.Id == command.CycleId);
        var file = submission?.Files.SingleOrDefault(f => f.Id == cycle?.SubmittedFileId);

        if (submission is null || cycle is null || file is null)
            return PackagingErrors.NotFound(command.PackagingSubmissionId);

        int rowCount;
        await using (var content = await fileStore.OpenReadAsync(
                         new StoredFile(file.FileName!, file.S3Bucket!, file.S3Key!), cancellationToken))
        {
            rowCount = await rowWriter.ReplaceAsync(
                file.Id, PackagingDataFile.ReadAsync(content, cancellationToken), cancellationToken);
        }

        var recorded = submission.RecordDataExtracted(cycle.Id, timeProvider.GetUtcNow());
        if (recorded.IsFailure)
            return recorded.Error;

        var saved = await repository.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
            return saved.Error;

        await transaction.CommitAsync(cancellationToken);
        return new ExtractPackagingDataResult(rowCount);
    }
}
