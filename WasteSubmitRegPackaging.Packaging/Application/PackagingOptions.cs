using System.ComponentModel.DataAnnotations;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>The <c>Packaging</c> section of the configuration.</summary>
internal sealed class PackagingOptions
{
    /// <summary>
    /// How long the CDP uploader has to report a file's result, in seconds, counted from when the file was sent to it.
    /// After that the upload is Failed and the producer can upload again.
    /// </summary>
    [Range(1, 3600)]
    public int UploadTimeoutSeconds { get; init; } = 240;

    /// <summary>How often to look for an uploaded file that is waiting to be validated, in seconds.</summary>
    [Range(1, 3600)]
    public int ValidationPollSeconds { get; init; } = 1;

    /// <summary>
    /// Whether this instance writes the rows of submitted files to <c>pkg_packaging_data_row</c>, in the background.
    /// Off unless switched on per environment, because the service needs read access to the packaging files bucket
    /// first. While it is off, submitted cycles wait; nothing is lost.
    /// </summary>
    public bool DataExtractionEnabled { get; init; }

    /// <summary>How often to look for a submitted file whose rows haven't been written, in seconds.</summary>
    [Range(1, 3600)]
    public int DataExtractionPollSeconds { get; init; } = 5;

    /// <summary>
    /// Only when run locally: the URL of the S3 emulator the CDP uploader puts files in. In CDP it is empty, and the
    /// service's own AWS settings are used.
    /// </summary>
    public string? S3ServiceUrl { get; init; }
}
