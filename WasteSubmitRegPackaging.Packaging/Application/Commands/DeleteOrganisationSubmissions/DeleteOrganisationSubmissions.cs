using Microsoft.EntityFrameworkCore;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Application.Commands.DeleteOrganisationSubmissions;

internal sealed record DeleteOrganisationSubmissionsCommand(string ReferenceNumber) : ICommand<DeleteOrganisationSubmissionsResult>;

internal sealed record DeleteOrganisationSubmissionsResult(int DeletedSubmissions);

/// <summary>
/// Test environments only: deletes every packaging submission of an organisation, for every period and compliance
/// scheme, so a test can start with none. All of it goes in one transaction, or none of it.
///
/// It is SQL, not a method on the aggregate: deleting is not a step of the workflow. The files stay in S3, which this
/// service only reads, and the outbox keeps its messages: they are a record of what happened.
/// </summary>
internal sealed class DeleteOrganisationSubmissionsHandler(PackagingDbContext dbContext, IOrganisationLookup organisations)
    : ICommandHandler<DeleteOrganisationSubmissionsCommand, DeleteOrganisationSubmissionsResult>
{
    public async Task<Result<DeleteOrganisationSubmissionsResult>> HandleAsync(
        DeleteOrganisationSubmissionsCommand command, CancellationToken cancellationToken)
    {
        if (await organisations.FindIdAsync(command.ReferenceNumber, cancellationToken) is not { } organisationId)
            return PackagingErrors.OrganisationNotFound;

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var database = dbContext.Database;

        // Locked first, so nothing changes these submissions while they are deleted, and so this waits for a background
        // worker to finish with a file or cycle it has locked. The order avoids a deadlock: a request changes the
        // submission before its files and cycles, and the extraction worker holds the cycle while it writes rows for
        // the file.
        //
        // Only the submissions locked here are deleted. One started meanwhile is kept, as if it had come just after.
        var locked = await database.SqlQuery<Guid>(
            $"SELECT id FROM pkg_packaging_submission WHERE organisation_id = {organisationId} ORDER BY id FOR UPDATE")
            .ToListAsync(cancellationToken);
        var ids = locked.ToArray();
        await database.ExecuteSqlAsync(
            $"SELECT id FROM pkg_submission_cycle WHERE packaging_submission_id = ANY({ids}) ORDER BY id FOR UPDATE",
            cancellationToken);
        await database.ExecuteSqlAsync(
            $"SELECT id FROM pkg_submission_file WHERE packaging_submission_id = ANY({ids}) ORDER BY id FOR UPDATE",
            cancellationToken);

        await database.ExecuteSqlAsync($"""
            DELETE FROM pkg_packaging_data_row r USING pkg_submission_file f
            WHERE r.submission_file_id = f.id AND f.packaging_submission_id = ANY({ids})
            """, cancellationToken);
        await database.ExecuteSqlAsync($"""
            DELETE FROM pkg_submission_file_issue i USING pkg_submission_file f
            WHERE i.submission_file_id = f.id AND f.packaging_submission_id = ANY({ids})
            """, cancellationToken);

        // Files before cycles: a file's reference to its cycle is checked at once, a cycle's to its file at commit.
        await database.ExecuteSqlAsync(
            $"DELETE FROM pkg_submission_file WHERE packaging_submission_id = ANY({ids})", cancellationToken);
        await database.ExecuteSqlAsync(
            $"DELETE FROM pkg_submission_cycle WHERE packaging_submission_id = ANY({ids})", cancellationToken);
        var deleted = await database.ExecuteSqlAsync(
            $"DELETE FROM pkg_packaging_submission WHERE id = ANY({ids})", cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new DeleteOrganisationSubmissionsResult(deleted);
    }
}