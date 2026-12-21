using Microsoft.EntityFrameworkCore;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.ValidatePackagingFile;

internal sealed record ValidatePackagingFileCommand(Guid FileId) : ICommand<ValidatePackagingFileResult>;

/// <param name="Check">What was found. Null when there was nothing to do: the file isn't waiting, or another instance is validating it.</param>
internal sealed record ValidatePackagingFileResult(PackagingFileCheck? Check);

/// <summary>
/// Validates a stored file and records the result. This is the only thing that makes a file Valid or Invalid.
///
/// Validation is a step of its own, after the upload and apart from it: the file waits as <c>Validating</c> until
/// this runs, and callers re-read the submission until its next step moves on. <c>PackagingFileValidationWorker</c>
/// calls it for each file that is waiting. It has no endpoint.
///
/// The file's row is locked until the result is saved, so two instances can't validate the same file. If the file
/// can't be fetched, this throws and the file is still <c>Validating</c>.
/// </summary>
internal sealed class ValidatePackagingFileHandler(
    PackagingDbContext dbContext,
    IPackagingSubmissionRepository repository,
    IPackagingFileValidator validator,
    TimeProvider timeProvider)
    : ICommandHandler<ValidatePackagingFileCommand, ValidatePackagingFileResult>
{
    public async Task<Result<ValidatePackagingFileResult>> HandleAsync(
        ValidatePackagingFileCommand command, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // SKIP LOCKED: if another instance holds the file, it is validating it, so leave it to it.
        var toValidate = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT f.id AS "Value"
            FROM pkg_submission_file f
            WHERE f.id = {command.FileId} AND f.status = 'Validating'
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        if (toValidate.Count == 0)
            return new ValidatePackagingFileResult(Check: null);

        var submission = (await repository.GetByFileIdAsync(command.FileId, cancellationToken))!;
        var file = submission.Files.Single(f => f.Id == command.FileId);

        var check = await validator.CheckAsync(
            new StoredFile(file.FileName!, file.S3Bucket!, file.S3Key!), cancellationToken);

        var recorded = submission.RecordFileValidated(file, check, timeProvider.GetUtcNow());
        if (recorded.IsFailure)
            return recorded.Error;

        repository.AddFileIssues(file.Id, check.Issues);

        var saved = await repository.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
            return saved.Error;

        await transaction.CommitAsync(cancellationToken);
        return new ValidatePackagingFileResult(check);
    }
}
