using Amazon.S3;
using Amazon.S3.Model;
using NSubstitute;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class StoredFileReaderTest
{
    [Fact]
    public async Task It_opens_the_file_at_its_bucket_and_key()
    {
        using var content = new MemoryStream();
        var s3 = Substitute.For<IAmazonS3>();
        s3.GetObjectAsync("bucket", "key", Arg.Any<CancellationToken>())
            .Returns(new GetObjectResponse { ResponseStream = content });

        var stream = await new StoredFileReader(s3).OpenAsync(
            new StoredFile("packaging.csv", "bucket", "key"), TestContext.Current.CancellationToken);

        Assert.Same(content, stream);
    }
}
