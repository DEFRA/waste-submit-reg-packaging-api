using System.ComponentModel.DataAnnotations;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Endpoints;

// Request shapes: public, with nullable value types and [Required], as Registration's (see RegistrationRequests.cs
// for why). Only shape rules go here; business rules live in handlers and the domain.

public sealed class StartPackagingFileUploadRequest
{
    [Required]
    public Guid? OrganisationId { get; init; }

    /// <summary>Set when a compliance scheme submits for its members.</summary>
    public Guid? ComplianceSchemeId { get; init; }

    /// <summary>The submission period's <c>id</c>, as the submission period tiles give it.</summary>
    [Required]
    public int? SubmissionPeriodId { get; init; }

    /// <summary>
    /// The <c>fileId</c> of an upload the caller started and now abandons, because it can't say whether a file was
    /// sent for it: its user was signed out when the upload form was sent. Only the newest upload is abandoned, and
    /// only if no file has been recorded as sent for it; otherwise this is ignored.
    /// </summary>
    public Guid? AbandonedFileId { get; init; }
}

/// <param name="CallbackPath">
/// The path on this API to give the CDP uploader as its <c>callback</c>, after this API's base URL. It holds a secret:
/// don't log it or send it to the browser.
/// </param>
internal sealed record StartPackagingFileUploadResponse(Guid PackagingSubmissionId, Guid FileId, string CallbackPath);

public sealed class RecordPackagingFileSentRequest
{
    /// <summary>The <c>fileId</c> from starting the upload whose file was sent.</summary>
    [Required]
    public Guid? FileId { get; init; }
}

/// <summary>
/// The CDP uploader's callback payload (cdp-documentation, how-to/file-upload.md). Only the fields used are bound.
/// The upload form's file input must be named <c>file</c>; a callback without it is recorded as a rejected file.
/// </summary>
public sealed class PackagingFileScanResultRequest
{
    [Required]
    public PackagingFileScanResultFormRequest? Form { get; init; }

    /// <summary>What the caller gave the uploader as <c>metadata</c> when it started the upload, sent back as it was.</summary>
    public PackagingFileScanResultMetadataRequest? Metadata { get; init; }
}

public sealed class PackagingFileScanResultMetadataRequest
{
    /// <summary>
    /// The caller's own reference for this one upload. Several uploads can be started for one file row, and only the
    /// first to report is kept: this says which one that was.
    /// </summary>
    [StringLength(100)]
    public string? UploadReference { get; init; }
}

public sealed class PackagingFileScanResultFormRequest
{
    public PackagingFileScanResultFileRequest? File { get; init; }
}

public sealed class PackagingFileScanResultFileRequest
{
    /// <summary><c>complete</c> when the file was stored; anything else (<c>rejected</c>) means it wasn't.</summary>
    [Required]
    public string? FileStatus { get; init; }

    [StringLength(260)]
    public string? Filename { get; init; }

    /// <summary>The type the browser said the file was. Logged when the file is refused for its type.</summary>
    [StringLength(255)]
    public string? ContentType { get; init; }

    /// <summary>The type the uploader made of the file's content, if it could. Logged likewise.</summary>
    [StringLength(255)]
    public string? DetectedContentType { get; init; }

    [StringLength(100)]
    public string? S3Bucket { get; init; }

    [StringLength(1024)]
    public string? S3Key { get; init; }

    /// <summary>The uploader's stable code for a rejected file, for example <c>FILE_VIRUS</c>.</summary>
    [StringLength(100)]
    public string? ErrorCode { get; init; }

    [StringLength(1000)]
    public string? ErrorMessage { get; init; }
}

public sealed class RecordPackagingResubmissionFeePaymentRequest
{
    /// <summary>PLACEHOLDER: the reference of the payment for this cycle's resubmission fee.</summary>
    [Required, StringLength(100)]
    public string? PaymentReference { get; init; }
}

public sealed class SubmitPackagingSubmissionRequest
{
    /// <summary>The file the producer checked. A newer upload makes this a 409.</summary>
    [Required]
    public Guid? FileId { get; init; }

    /// <summary>The name given on the declaration, when the caller knows it.</summary>
    [StringLength(200)]
    public string? SubmittedBy { get; init; }
}

public sealed class RecordPackagingRegulatorDecisionRequest
{
    [Required, EnumDataType(typeof(PackagingRegulatorDecision))]
    public PackagingRegulatorDecision? Decision { get; init; }

    [StringLength(4000)]
    public string? Comments { get; init; }
}
