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
}
