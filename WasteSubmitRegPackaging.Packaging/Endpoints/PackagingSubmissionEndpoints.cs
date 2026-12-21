using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingFileScanResult;
using WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingFileSent;
using WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingRegulatorDecision;
using WasteSubmitRegPackaging.Packaging.Application.Commands.RecordPackagingResubmissionFeePayment;
using WasteSubmitRegPackaging.Packaging.Application.Commands.StartPackagingFileUpload;
using WasteSubmitRegPackaging.Packaging.Application.Commands.SubmitPackagingSubmission;
using WasteSubmitRegPackaging.Packaging.Application.Commands.ValidatePackagingFile;
using WasteSubmitRegPackaging.Packaging.Application.Queries.GetPackagingFileContent;
using WasteSubmitRegPackaging.Packaging.Application.Queries.GetPackagingSubmission;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackaging.Packaging.Endpoints;

/// <summary>
/// The packaging data workflow: the whole flow, thin (docs/packaging_workflow.md).
///
/// <b>Published:</b> the endpoints a first submission uses: start an upload, say the file was sent, read the
/// submission, the CDP uploader's callback, download the file, and submit it. The rest are <b>SAMPLES</b>, marked "(sample)" and left out of the v1 OpenAPI document. The
/// Manage Obligations endpoints under <c>/packaging/{packagingYear}</c> are real and aren't marked.
///
/// Every producer and regulator endpoint returns the same view, with the status and the next step.
/// </summary>
internal static class PackagingSubmissionEndpoints
{
    private const string Area = "packaging submission";
    private const string Tag = "Packaging submissions";

    public static void Map(IEndpointRouteBuilder app)
    {
        // Published: what uploading a file and submitting it need.
        var upload = app.MapGroup("/packaging/submissions").WithTags(Tag);

        upload.MapGet("/{packagingSubmissionId:guid}", GetPackagingSubmission)
            .WithName("GetPackagingSubmission")
            .WithSummary("A packaging submission, with its status and next step")
            .WithDescription(
                "nextStep says what the producer does next: UploadFile, AwaitFileCheck (the file is being scanned or " +
                "validated: ask again), FixErrors, PayResubmissionFee or SubmitToRegulator. A file the uploader " +
                "rejected has the uploader's error code in rejectionCode. An Invalid file has EPR's error code there: 80 " +
                "(the column headings aren't the expected ones, or the CSV can't be parsed) or 82 (no rows). A file " +
                "whose result didn't come in time is " +
                "Failed. latestFile is the newest upload a file was sent for. uploadReference is the reference the " +
                "caller gave the uploader for the upload whose result was kept.")
            .RequireAuthorization(ModulePolicies.Read)
            .RequireProducer();

        upload.MapGet("/", FindPackagingSubmission)
            .WithName("FindPackagingSubmission")
            .WithSummary("A submitter's packaging submission for a submission period, or 404 if not started")
            .WithDescription(
                "What a list of periods shows for one period: the submission's status, as GetPackagingSubmission " +
                "returns it. 404 packaging.not_started when nothing has been uploaded for the period yet.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization(ModulePolicies.Read)
            .RequireProducer();

        upload.MapPost("/file-uploads", StartPackagingFileUpload)
            .WithName("StartPackagingFileUpload")
            .WithSummary("Start a file upload. The first one creates the packaging submission")
            .WithDescription(
                "Give the CDP uploader this API's URL followed by callbackPath as its callback. callbackPath holds a " +
                "secret: don't log it or send it to the browser. The upload form's file input must be named \"file\". " +
                "While a file is being uploaded for the submission, no other upload can start: the answer is 409 with " +
                "errorCode packaging.upload_in_progress and the submission's id in packagingSubmissionId. " +
                "Once the submission is with the regulator the answer is 409 packaging.upload_not_allowed, also " +
                "with packagingSubmissionId. " +
                "abandonedFileId names an upload the caller started and can't say a file was sent for: if it is the " +
                "newest upload and no file was recorded as sent, it is Failed, a report that comes for it is " +
                "ignored, and the upload started is a new one.")
            .ProducesBadRequestProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(ModulePolicies.Write)
            .RequireProducer();

        upload.MapPost("/{packagingSubmissionId:guid}/file-sent", RecordPackagingFileSent)
            .WithName("RecordPackagingFileSent")
            .WithSummary("The file has gone to the CDP uploader. Returns the submission, with its next step")
            .WithDescription(
                "Call it when the uploader sends the browser back, and each time you ask for the result after that, " +
                "in place of reading the submission. fileId is the one starting that upload gave. The first call " +
                "starts the time limit for the uploader's report. If the limit passes, the file is Failed and " +
                "nextStep is UploadFile. A call for any file but the newest upload changes nothing. 409 " +
                "packaging.upload_not_allowed if the submission has since gone to the regulator.")
            .ProducesBadRequestProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(ModulePolicies.Write)
            .RequireProducer();

        upload.MapGet("/{packagingSubmissionId:guid}/files/{fileId:guid}/content", GetPackagingFileContent)
            .WithName("GetPackagingFileContent")
            .WithSummary("A file the producer uploaded, as it was uploaded")
            .WithDescription(
                "The CSV file, as an attachment with the name it was uploaded with. 404 packaging.file_not_found " +
                "for a file the uploader didn't store: one still uploading, failed or rejected.")
            .Produces(StatusCodes.Status200OK, contentType: "text/csv")
            .RequireAuthorization(ModulePolicies.Read)
            .RequireProducer();

        upload.MapPost("/{packagingSubmissionId:guid}/submit", SubmitPackagingSubmission)
            .WithName("SubmitPackagingSubmission")
            .WithSummary("Submit the checked file to the regulator. Returns the submission")
            .WithDescription(
                "fileId is the file the producer was shown. 409 packaging.file_not_current if a newer file has been " +
                "uploaded since, and 409 packaging.step_not_available if submitting isn't the next step. The " +
                "file's rows are written to the database afterwards, in the background.")
            .ProducesBadRequestProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(ModulePolicies.Write)
            .RequireProducer();

        var producer = app.MapGroup("/packaging/submissions").AsSample(Tag, Area);

        producer.MapPost("/{packagingSubmissionId:guid}/resubmission-fee-payment", RecordPackagingResubmissionFeePayment)
            .WithName("RecordPackagingResubmissionFeePayment")
            .WithSummary("Resubmissions only: record the payment reference for the fee (sample, placeholder)")
            .RequireAuthorization(ModulePolicies.Write)
            .RequireProducer();

        // The CDP uploader's callback. It is the one endpoint with no API key and no user: the uploader sends neither,
        // so the secret token in the URL is what protects it. EndpointConventionsTest lists it by name.
        app.MapGroup("/packaging/file-uploads").WithTags(Tag)
            .MapPost("/{fileId:guid}/scan-result/{token}", RecordPackagingFileScanResult)
            .WithName("RecordPackagingFileScanResult")
            .WithSummary("The CDP uploader's callback: a file was stored or rejected")
            .WithDescription(
                "Called by the CDP uploader, not by a frontend. It takes no API key: the token in the path is the secret.")
            .ProducesBadRequestProblem()
            .AllowAnonymous();

        app.MapGroup("/regulator/packaging/submissions").AsSample("Regulator", Area)
            .MapPost("/{packagingSubmissionId:guid}/decision", RecordPackagingRegulatorDecision)
            .WithName("RecordPackagingRegulatorDecision")
            .WithSummary("Accept or reject a packaging submission (sample)")
            .RequireAuthorization(ModulePolicies.Write)
            .RequireRegulator();
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> FindPackagingSubmission(
        [FromQuery, Required] Guid organisationId,
        [FromQuery] Guid? complianceSchemeId,
        [FromQuery, Required] int submissionPeriodId,
        [FromServices] ICurrentUser currentUser,
        [FromServices] IQueryHandler<FindPackagingSubmissionQuery, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new FindPackagingSubmissionQuery(currentUser.Producer!, organisationId, complianceSchemeId, submissionPeriodId),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> GetPackagingSubmission(
        Guid packagingSubmissionId,
        [FromServices] ICurrentUser currentUser,
        [FromServices] IQueryHandler<GetPackagingSubmissionQuery, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new GetPackagingSubmissionQuery(new PackagingSubmissionId(packagingSubmissionId), currentUser.Producer!),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> GetPackagingFileContent(
        Guid packagingSubmissionId,
        Guid fileId,
        [FromServices] ICurrentUser currentUser,
        [FromServices] IQueryHandler<GetPackagingFileContentQuery, PackagingFileContent> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new GetPackagingFileContentQuery(
                currentUser.Producer!, new PackagingSubmissionId(packagingSubmissionId), fileId),
            cancellationToken);

        return result.IsSuccess
            ? TypedResults.Stream(result.Value.Content, "text/csv", result.Value.FileName)
            : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<StartPackagingFileUploadResponse>, ProblemHttpResult>> StartPackagingFileUpload(
        StartPackagingFileUploadRequest request,
        [FromServices] ICurrentUser currentUser,
        [FromServices] ICommandHandler<StartPackagingFileUploadCommand, StartPackagingFileUploadResult> handler,
        CancellationToken cancellationToken)
    {
        // The Required checks have already run, so the ! operators are safe.
        var result = await handler.HandleAsync(
            new StartPackagingFileUploadCommand(
                currentUser.Producer!, request.OrganisationId!.Value, request.ComplianceSchemeId, request.SubmissionPeriodId!.Value,
                request.AbandonedFileId),
            cancellationToken);

        if (result.IsFailure)
            return result.Error.ToProblem();

        if (result.Value.Refused is { } refused)
            return RefusedUploadProblem(refused, result.Value.PackagingSubmissionId);

        return TypedResults.Ok(new StartPackagingFileUploadResponse(
            result.Value.PackagingSubmissionId,
            result.Value.FileId,
            $"/packaging/file-uploads/{result.Value.FileId}/scan-result/{result.Value.CallbackToken}"));
    }

    /// <summary>The usual problem for the error, and which submission the upload is for, so the caller can show it.</summary>
    private static ProblemHttpResult RefusedUploadProblem(Error refused, Guid packagingSubmissionId)
    {
        var problem = refused.ToProblem();
        problem.ProblemDetails.Extensions["packagingSubmissionId"] = packagingSubmissionId;
        return problem;
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> RecordPackagingFileSent(
        Guid packagingSubmissionId,
        RecordPackagingFileSentRequest request,
        [FromServices] ICurrentUser currentUser,
        [FromServices] ICommandHandler<RecordPackagingFileSentCommand, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new RecordPackagingFileSentCommand(
                currentUser.Producer!, new PackagingSubmissionId(packagingSubmissionId), request.FileId!.Value),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> RecordPackagingFileScanResult(
        Guid fileId,
        string token,
        PackagingFileScanResultRequest request,
        [FromServices] ICommandHandler<RecordPackagingFileScanResultCommand, Unit> handler,
        [FromServices] ICommandHandler<ValidatePackagingFileCommand, Unit> validate,
        CancellationToken cancellationToken)
    {
        // A callback whose form has no "file" is recorded as rejected, like any other file that wasn't stored. It
        // means the upload form's file input isn't named "file". Answering it with an error would only make the
        // uploader send it again. (A form sent with no file chosen never gets here: the uploader sends no callback.)
        var file = request.Form!.File;

        // "complete" with a place in S3 is a stored file. Anything else was rejected and not stored.
        var stored = file is { FileStatus: "complete", Filename: not null, S3Bucket: not null, S3Key: not null }
            ? new StoredFile(file.Filename, file.S3Bucket, file.S3Key)
            : null;

        var result = await handler.HandleAsync(
            new RecordPackagingFileScanResultCommand(
                fileId, token, file?.Filename, stored, file?.ErrorCode, file?.ErrorMessage,
                request.Metadata?.UploadReference, file?.ContentType, file?.DetectedContentType),
            cancellationToken);

        if (result.IsFailure)
            return result.Error.ToProblem();

        // PLACEHOLDER trigger for validation. The file is stored and saved as Validating; validating it is a separate
        // command, started here until there is a background worker to call it: then delete this line. Nothing else
        // changes. The uploader waits while the whole file is read, which takes seconds for the largest. The result
        // isn't its concern: a file that is no longer Validating (a repeated callback) is simply left alone.
        if (stored is not null)
            await validate.HandleAsync(new ValidatePackagingFileCommand(fileId), cancellationToken);

        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> RecordPackagingResubmissionFeePayment(
        Guid packagingSubmissionId,
        RecordPackagingResubmissionFeePaymentRequest request,
        [FromServices] ICurrentUser currentUser,
        [FromServices] ICommandHandler<RecordPackagingResubmissionFeePaymentCommand, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new RecordPackagingResubmissionFeePaymentCommand(
                currentUser.Producer!,
                new PackagingSubmissionId(packagingSubmissionId),
                request.PaymentReference!),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> SubmitPackagingSubmission(
        Guid packagingSubmissionId,
        SubmitPackagingSubmissionRequest request,
        [FromServices] ICurrentUser currentUser,
        [FromServices] ICommandHandler<SubmitPackagingSubmissionCommand, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new SubmitPackagingSubmissionCommand(
                currentUser.Producer!, new PackagingSubmissionId(packagingSubmissionId), request.FileId!.Value, request.SubmittedBy),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<PackagingSubmissionView>, ProblemHttpResult>> RecordPackagingRegulatorDecision(
        Guid packagingSubmissionId,
        RecordPackagingRegulatorDecisionRequest request,
        [FromServices] ICurrentUser currentUser,
        [FromServices] ICommandHandler<RecordPackagingRegulatorDecisionCommand, PackagingSubmissionView> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(
            new RecordPackagingRegulatorDecisionCommand(
                currentUser.Regulator!, new PackagingSubmissionId(packagingSubmissionId), request.Decision!.Value, request.Comments),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }
}
