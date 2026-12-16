using Amazon.S3;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>Reads packaging files from the S3 bucket the CDP uploader put them in.</summary>
internal sealed class S3PackagingFileStore(IAmazonS3 s3) : IPackagingFileStore
{
    public async Task<Stream> OpenReadAsync(StoredFile file, CancellationToken cancellationToken)
    {
        var response = await s3.GetObjectAsync(file.S3Bucket, file.S3Key, cancellationToken);
        return response.ResponseStream;
    }
}
