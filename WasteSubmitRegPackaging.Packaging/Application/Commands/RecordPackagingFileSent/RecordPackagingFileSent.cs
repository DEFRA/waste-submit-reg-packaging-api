using Microsoft.Extensions.Options;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingFileSent;

/// <param name="FileId">The file the caller was given when it started the upload it is talking about.</param>
internal sealed record RecordPackagingFileSentCommand(
    ProducerUser Producer, PackagingSubmissionId PackagingSubmissionId, Guid FileId)
    : ICommand<PackagingSubmissionView>;

/// <summary>
/// The file has gone to the CDP uploader: the uploader has sent the browser back to the caller. From now the upload
/// is in progress, so no other can start, and the uploader has <see cref="PackagingOptions.UploadTimeoutSeconds"/>
/// to report its result before the upload is Failed.
///
/// The page that waits for the result calls this each time it asks, in place of reading the submission: only the
/// first call records that the file was sent, and a call after the time limit saves the upload as Failed. It names
/// the file, so a call about any file but the newest upload records nothing.
/// </summary>
internal sealed class RecordPackagingFileSentHandler(
    IPackagingSubmissionRepository repository,
    IOptions<PackagingOptions> options,
    TimeProvider timeProvider)
    : ICommandHandler<RecordPackagingFileSentCommand, PackagingSubmissionView>
{
    public async Task<Result<PackagingSubmissionView>> HandleAsync(
        RecordPackagingFileSentCommand command, CancellationToken cancellationToken)
    {
        var submission = await repository.GetAsync(command.PackagingSubmissionId, cancellationToken);
        if (submission is null)
            return PackagingErrors.NotFound(command.PackagingSubmissionId);

        if (!command.Producer.ActsFor(submission.OrganisationId))
            return PackagingErrors.NotYourOrganisation;

        var now = timeProvider.GetUtcNow();
        var sent = submission.RecordFileSent(
            command.FileId, now, TimeSpan.FromSeconds(options.Value.UploadTimeoutSeconds));
        if (sent.IsFailure)
            return sent.Error;

        var saved = await repository.SaveChangesAsync(cancellationToken);
        return saved.IsSuccess ? PackagingSubmissionView.From(submission, now) : saved.Error;
    }
}
