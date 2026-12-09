using System.Security.Cryptography;
using System.Text;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingFileScanResult;

/// <param name="Stored">Where the uploader put the file, or null if it rejected it.</param>
/// <param name="RejectionCode">The uploader's code for why it rejected the file, for example <c>FILE_VIRUS</c>.</param>
/// <param name="RejectionReason">Why the uploader rejected the file, in its words.</param>
/// <param name="UploadReference">The caller's reference for the upload this report is for, if it gave the uploader one.</param>
internal sealed record RecordPackagingFileScanResultCommand(
    Guid FileId, string CallbackToken, string? FileName, StoredFile? Stored, string? RejectionCode, string? RejectionReason,
    string? UploadReference = null)
    : ICommand<Unit>;

/// <summary>
/// The CDP uploader's callback: the file has been scanned, and either stored in S3 or rejected.
///
/// The callback has no credentials and no user. The file id in the URL says which upload it is for, and so which
/// submission; the token in the URL proves the caller was given that URL. A repeated callback changes nothing, and
/// nor does one that comes after the upload's time limit: that upload is Failed, and is saved so here if it wasn't.
///
/// It only records what the uploader said. A stored file is left <c>Validating</c>; validating it is a separate
/// step (<c>ValidatePackagingFile</c>), so the uploader is answered at once however long validation takes.
/// </summary>
internal sealed class RecordPackagingFileScanResultHandler(
    IPackagingSubmissionRepository repository,
    TimeProvider timeProvider)
    : ICommandHandler<RecordPackagingFileScanResultCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(
        RecordPackagingFileScanResultCommand command, CancellationToken cancellationToken)
    {
        var submission = await repository.GetByFileIdAsync(command.FileId, cancellationToken);
        var file = submission?.Files.SingleOrDefault(f => f.Id == command.FileId);

        if (submission is null || file is null || !TokensMatch(file.CallbackToken, command.CallbackToken))
            return PackagingErrors.FileNotFound;

        var now = timeProvider.GetUtcNow();

        // Too late: the time limit passed before this report came.
        if (submission.FailUploadIfTimedOut(now))
        {
            var failed = await repository.SaveChangesAsync(cancellationToken);
            return failed.IsSuccess ? Unit.Value : failed.Error;
        }

        // Nor does a report for a cycle that has since been submitted: its file is the one that was submitted.
        if (file.Status != PackagingFileStatus.Uploading || submission.Status != PackagingSubmissionStatus.InProgress)
            return Unit.Value;

        if (command.Stored is { } stored)
            submission.RecordFileStored(file, stored, now, command.UploadReference);
        else
            submission.RecordFileRejected(
                file, command.FileName, command.RejectionCode, command.RejectionReason, now, command.UploadReference);

        var saved = await repository.SaveChangesAsync(cancellationToken);
        return saved.IsSuccess ? Unit.Value : saved.Error;
    }

    private static bool TokensMatch(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}
