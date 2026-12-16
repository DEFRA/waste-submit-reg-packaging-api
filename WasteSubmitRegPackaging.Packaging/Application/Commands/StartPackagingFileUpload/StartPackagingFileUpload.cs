using System.Security.Cryptography;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SharedKernel.Users;
using WasteSubmitRegPackaging.SubmissionPeriods.Contracts;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.StartPackagingFileUpload;

/// <param name="SubmissionPeriodId">The submission period's id, as the tiles give it.</param>
/// <param name="AbandonedFileId">
/// An upload the caller started and now abandons, because it can't say whether a file was sent for it. See
/// <c>PackagingSubmission.StartFileUpload</c>.
/// </param>
internal sealed record StartPackagingFileUploadCommand(
    ProducerUser Producer, Guid OrganisationId, Guid? ComplianceSchemeId, int SubmissionPeriodId,
    Guid? AbandonedFileId = null)
    : ICommand<StartPackagingFileUploadResult>;

/// <param name="CallbackToken">The secret that goes in the callback URL given to the uploader.</param>
/// <param name="Refused">
/// Set when no upload was started for a submission that exists: a file is already being uploaded for it
/// (<c>packaging.upload_in_progress</c>), or it is with the regulator (<c>packaging.upload_not_allowed</c>). The
/// endpoint answers 409 with the submission's id, so the caller can show that submission.
/// </param>
internal sealed record StartPackagingFileUploadResult(
    Guid PackagingSubmissionId, Guid FileId, string CallbackToken, Error? Refused = null);

/// <summary>
/// The start of an upload, and the only place a packaging submission is created: the first upload for a submitter
/// and period creates it, and every later one finds it. Nothing is recorded before this (the tile and "before you
/// start" are navigation).
///
/// The caller then starts the upload with the CDP uploader, giving it the callback URL for this file; the uploader
/// reports the result to <c>RecordPackagingFileScanResult</c>.
/// </summary>
internal sealed class StartPackagingFileUploadHandler(
    IPackagingSubmissionRepository repository,
    ISubmissionPeriodsApi submissionPeriods,
    TimeProvider timeProvider)
    : ICommandHandler<StartPackagingFileUploadCommand, StartPackagingFileUploadResult>
{
    public async Task<Result<StartPackagingFileUploadResult>> HandleAsync(
        StartPackagingFileUploadCommand command, CancellationToken cancellationToken)
    {
        if (!command.Producer.ActsFor(command.OrganisationId))
            return PackagingErrors.NotYourOrganisation;

        var now = timeProvider.GetUtcNow();

        var submission = await repository.FindAsync(
            command.OrganisationId, command.ComplianceSchemeId, command.SubmissionPeriodId, cancellationToken);

        if (submission is null)
        {
            var period = (await submissionPeriods.GetPackagingSubmissionPeriodsAsync(cancellationToken))
                .SingleOrDefault(p => p.Id == command.SubmissionPeriodId);
            if (period is null)
                return PackagingErrors.UnknownSubmissionPeriod(command.SubmissionPeriodId);

            // Still to add: is the period open for this submitter (ISubmissionPeriodsApi), and does the user act
            // for the compliance scheme.

            submission = PackagingSubmission.Start(
                command.Producer, command.OrganisationId, command.ComplianceSchemeId,
                period.Id, period.Year, period.RegistrationYear, now);
            repository.Add(submission);
        }

        var started = submission.StartFileUpload(command.Producer, NewCallbackToken(), now, command.AbandonedFileId);
        if (started.IsFailure)
        {
            return started.Error.Code is "packaging.upload_in_progress" or "packaging.upload_not_allowed"
                ? new StartPackagingFileUploadResult(submission.Id.Value, Guid.Empty, string.Empty, Refused: started.Error)
                : started.Error;
        }

        var saved = await repository.SaveChangesAsync(cancellationToken);
        return saved.IsSuccess
            ? new StartPackagingFileUploadResult(submission.Id.Value, started.Value.Id, started.Value.CallbackToken)
            : saved.Error;
    }

    private static string NewCallbackToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
