using Amazon.S3;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Checks that the first line of a stored file has the required columns, in order. The rows aren't checked yet.
/// </summary>
internal sealed class PackagingFileValidator(IAmazonS3 s3) : IPackagingFileValidator
{
    /// <summary>The columns of a packaging data file, in the order they must appear.</summary>
    internal static readonly string[] RequiredColumns =
    [
        "organisation_id",
        "subsidiary_id",
        "organisation_size",
        "submission_period",
        "packaging_activity",
        "packaging_type",
        "packaging_class",
        "packaging_material",
        "packaging_material_subtype",
        "from_country",
        "to_country",
        "packaging_material_weight",
        "packaging_material_units",
        "transitional_packaging_units",
        "ram_rag_rating"
    ];

    // Far longer than the required header. A large file with no line breaks is never read into memory whole.
    private const int MaxHeaderLength = 4096;

    public async Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken)
    {
        var columns = await ReadColumnsAsync(file, cancellationToken);

        return columns.SequenceEqual(RequiredColumns)
            ? PackagingFileCheck.Passed
            : new PackagingFileCheck(ErrorCount: 1, WarningCount: 0);
    }

    private async Task<IEnumerable<string>> ReadColumnsAsync(StoredFile file, CancellationToken cancellationToken)
    {
        using var stored = await s3.GetObjectAsync(file.S3Bucket, file.S3Key, cancellationToken);
        // Skips the byte order mark that Excel adds.
        using var reader = new StreamReader(stored.ResponseStream);

        var buffer = new char[MaxHeaderLength];
        var length = await reader.ReadBlockAsync(buffer, cancellationToken);
        var firstLine = new string(buffer, 0, length).Split('\r', '\n')[0];

        return firstLine.Split(',').Select(column => column.Trim('"'));
    }
}
