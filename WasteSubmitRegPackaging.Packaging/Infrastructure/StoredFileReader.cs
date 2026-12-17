using Amazon.S3;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>Reads stored files from S3.</summary>
internal sealed class StoredFileReader(IAmazonS3 s3) : IStoredFileReader
{
    public async Task<Stream> OpenAsync(StoredFile file, CancellationToken cancellationToken)
    {
        var response = await s3.GetObjectAsync(file.S3Bucket, file.S3Key, cancellationToken);
        return response.ResponseStream;
    }
}
