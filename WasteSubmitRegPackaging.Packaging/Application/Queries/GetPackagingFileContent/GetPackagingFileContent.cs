using Microsoft.EntityFrameworkCore;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackaging.Packaging.Application.Queries.GetPackagingFileContent;

internal sealed record GetPackagingFileContentQuery(
    ProducerUser Producer, PackagingSubmissionId PackagingSubmissionId, Guid FileId)
    : IQuery<PackagingFileContent>;

/// <param name="Content">The file, for the caller to read and dispose.</param>
internal sealed record PackagingFileContent(string FileName, Stream Content);

/// <summary>
/// A file a producer uploaded, as it was uploaded, for them to download. Only a file the uploader stored has
/// content: one still uploading, failed or rejected is <c>packaging.file_not_found</c>.
/// </summary>
internal sealed class GetPackagingFileContentHandler(PackagingDbContext dbContext, IPackagingFileStore fileStore)
    : IQueryHandler<GetPackagingFileContentQuery, PackagingFileContent>
{
    public async Task<Result<PackagingFileContent>> HandleAsync(
        GetPackagingFileContentQuery query, CancellationToken cancellationToken)
    {
        var submission = await dbContext.PackagingSubmissions
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == query.PackagingSubmissionId, cancellationToken);

        if (submission is null)
            return PackagingErrors.NotFound(query.PackagingSubmissionId);

        if (!query.Producer.ActsFor(submission.OrganisationId))
            return PackagingErrors.NotYourOrganisation;

        var file = submission.Files.SingleOrDefault(f => f.Id == query.FileId);
        if (file is not { FileName: not null, S3Bucket: not null, S3Key: not null })
            return PackagingErrors.FileNotFound;

        var content = await fileStore.OpenReadAsync(
            new StoredFile(file.FileName, file.S3Bucket, file.S3Key), cancellationToken);

        return new PackagingFileContent(file.FileName, content);
    }
}
