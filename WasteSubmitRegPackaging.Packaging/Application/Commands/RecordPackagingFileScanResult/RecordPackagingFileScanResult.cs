using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingFileScanResult;

/// <param name="Stored">Where the uploader put the file, or null if it rejected it.</param>
/// <param name="RejectionCode">The uploader's code for why it rejected the file, for example <c>FILE_VIRUS</c>.</param>
/// <param name="RejectionReason">Why the uploader rejected the file, in its words.</param>
/// <param name="UploadReference">The caller's reference for the upload this report is for, if it gave the uploader one.</param>
/// <param name="DeclaredContentType">The type the browser said the file was. Only logged, when the file is refused for its type.</param>
/// <param name="DetectedContentType">The type the uploader made of the file's content, if it could. Only logged, likewise.</param>
internal sealed record RecordPackagingFileScanResultCommand(
    Guid FileId, string CallbackToken, string? FileName, StoredFile? Stored, string? RejectionCode, string? RejectionReason,
    string? UploadReference = null, string? DeclaredContentType = null, string? DetectedContentType = null)
    : ICommand<Unit>;

/// <summary>
/// The CDP uploader's callback: the file has been scanned, and either stored in S3 or rejected.
///
/// The callback has no credentials and no user. The file id in the URL says which upload it is for, and so which
/// submission; the token in the URL proves the caller was given that URL. A repeated callback changes nothing, and
/// nor does one that comes after the upload's time limit: that upload is Failed, and is saved so here if it wasn't.
///
/// It records what the uploader said, with one check of its own: a stored file must be named <c>.csv</c>. The
/// uploader is told to accept every type a browser is known to send for a CSV file, some of which (plain text, or
/// no particular type) other files have too, so the name is what says the file is meant as a CSV. One that isn't is
/// recorded as rejected, with the uploader's own code for a wrong type.
///
/// A stored file is left <c>Validating</c>; validating it is a separate step (<c>ValidatePackagingFile</c>), so the
/// uploader is answered at once however long validation takes.
/// </summary>
internal sealed partial class RecordPackagingFileScanResultHandler(
    IPackagingSubmissionRepository repository,
    TimeProvider timeProvider,
    ILogger<RecordPackagingFileScanResultHandler> logger)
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

        if (command.Stored is { } stored && IsNamedAsCsv(stored.FileName))
        {
            submission.RecordFileStored(file, stored, now, command.UploadReference);
        }
        else
        {
            var (code, reason) = command.Stored is null
                ? (command.RejectionCode, command.RejectionReason)
                : (InvalidTypeCode, "The file's name does not end in .csv");

            submission.RecordFileRejected(file, command.FileName, code, reason, now, command.UploadReference);

            // What browsers really send for a CSV file is only known from these. The file's name is the user's, so it
            // is not logged.
            if (code == InvalidTypeCode)
            {
                LogRefusedForType(
                    logger, command.FileId, command.Stored is null ? "the uploader" : "its name",
                    command.DeclaredContentType, command.DetectedContentType);
            }
        }

        var saved = await repository.SaveChangesAsync(cancellationToken);
        return saved.IsSuccess ? Unit.Value : saved.Error;
    }

    /// <summary>The CDP uploader's code for a file of a type it wasn't told to accept.</summary>
    private const string InvalidTypeCode = "FILE_INVALID_TYPE";

    private static bool IsNamedAsCsv(string fileName) =>
        fileName.TrimEnd().EndsWith(".csv", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Information, Message = "Packaging file {FileId} refused for its type by {RefusedBy}: declared {DeclaredContentType}, detected {DetectedContentType}")]
    private static partial void LogRefusedForType(
        ILogger logger, Guid fileId, string refusedBy, string? declaredContentType, string? detectedContentType);

    private static bool TokensMatch(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}
