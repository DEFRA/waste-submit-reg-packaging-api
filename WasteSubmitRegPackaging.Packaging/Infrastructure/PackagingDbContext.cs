using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Npgsql;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Persistence;
using WasteSubmitRegPackaging.SharedKernel.Results;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>Maps only the Packaging module's <c>pkg_*</c> tables.</summary>
internal sealed class PackagingDbContext(DbContextOptions<PackagingDbContext> options) : ModuleDbContext(options)
{
    public override string OutboxTableName => "pkg_outbox_message";

    public DbSet<PackagingSubmission> PackagingSubmissions => Set<PackagingSubmission>();

    public DbSet<SubmissionFileIssue> SubmissionFileIssues => Set<SubmissionFileIssue>();
}

/// <summary>
/// The EF mapping. Column names come from the snake_case convention and must match the changesets in
/// <c>changelog/changes/packaging/</c>; the database test checks this.
///
/// Files and cycles are owned by the submission, so they are always loaded and saved with it: the aggregate is one
/// unit, and no query has to remember to include them.
/// </summary>
internal sealed class PackagingSubmissionConfiguration : IEntityTypeConfiguration<PackagingSubmission>
{
    public void Configure(EntityTypeBuilder<PackagingSubmission> builder)
    {
        builder.ToTable("pkg_packaging_submission");

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id)
            .HasConversion(id => id.Value, value => new PackagingSubmissionId(value))
            .ValueGeneratedNever();

        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(40);

        // Optimistic concurrency on Postgres's xmin system column, as Registration.
        builder.Property<uint>("Version").IsRowVersion();

        builder.OwnsMany(s => s.Files, file =>
        {
            file.ToTable("pkg_submission_file");
            file.WithOwner().HasForeignKey("PackagingSubmissionId");
            file.HasKey(f => f.Id);

            // Ids are set in code, so EF treats a new entry in the list as an insert.
            file.Property(f => f.Id).ValueGeneratedNever();
            file.Property(f => f.Status).HasConversion<string>().HasMaxLength(20);
            file.Property(f => f.CallbackToken).HasMaxLength(64);
            file.Property(f => f.FileName).HasMaxLength(260);
            file.Property(f => f.S3Bucket).HasColumnName("s3_bucket").HasMaxLength(100);
            file.Property(f => f.S3Key).HasColumnName("s3_key").HasMaxLength(1024);
            file.Property(f => f.RejectionCode).HasMaxLength(100);
            file.Property(f => f.RejectionReason).HasMaxLength(1000);
            file.Property(f => f.UploadReference).HasMaxLength(100);
        });

        builder.OwnsMany(s => s.Cycles, cycle =>
        {
            cycle.ToTable("pkg_submission_cycle");
            cycle.WithOwner().HasForeignKey("PackagingSubmissionId");
            cycle.HasKey(c => c.Id);

            cycle.Property(c => c.Id).ValueGeneratedNever();
            cycle.Property(c => c.PaymentReference).HasMaxLength(100);
            cycle.Property(c => c.SubmittedBy).HasMaxLength(200);
            cycle.Property(c => c.Decision).HasConversion<string>().HasMaxLength(20);
            cycle.Property(c => c.DecisionComments).HasMaxLength(4000);
        });

        builder.Navigation(s => s.Files).HasField("_files").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(s => s.Cycles).HasField("_cycles").UsePropertyAccessMode(PropertyAccessMode.Field);

        // Worked out from the files and cycles, not stored.
        builder.Ignore(s => s.CurrentCycle);
        builder.Ignore(s => s.LatestFile);

        // Aggregates raise domain events in memory only.
        builder.Ignore(s => s.DomainEvents);
    }
}

/// <summary>Mapped on its own, not as part of the submission, so reading a submission doesn't load its files' issues.</summary>
internal sealed class SubmissionFileIssueConfiguration : IEntityTypeConfiguration<SubmissionFileIssue>
{
    public void Configure(EntityTypeBuilder<SubmissionFileIssue> builder)
    {
        builder.ToTable("pkg_submission_file_issue");
        // One row for each rule a file broke: a code is one rule.
        builder.HasKey(i => new { i.SubmissionFileId, i.Code });
        builder.Property(i => i.IssueType).HasConversion<string>().HasMaxLength(20);
        builder.Property(i => i.Code).HasMaxLength(10);
        builder.Property(i => i.ColumnName).HasMaxLength(100);
        // integer[]: every row number, however many.
        builder.Property(i => i.RowNumbers).HasColumnType("integer[]");
    }
}

internal sealed class PackagingSubmissionRepository(PackagingDbContext dbContext) : IPackagingSubmissionRepository
{
    public Task<PackagingSubmission?> GetAsync(PackagingSubmissionId id, CancellationToken cancellationToken) =>
        dbContext.PackagingSubmissions.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<PackagingSubmission?> FindAsync(
        Guid organisationId, Guid? complianceSchemeId, int submissionPeriodId, CancellationToken cancellationToken) =>
        dbContext.PackagingSubmissions.SingleOrDefaultAsync(
            s => s.OrganisationId == organisationId
                 && s.ComplianceSchemeId == complianceSchemeId
                 && s.SubmissionPeriodId == submissionPeriodId,
            cancellationToken);

    public Task<PackagingSubmission?> GetByFileIdAsync(Guid fileId, CancellationToken cancellationToken) =>
        dbContext.PackagingSubmissions.SingleOrDefaultAsync(s => s.Files.Any(f => f.Id == fileId), cancellationToken);

    public void Add(PackagingSubmission submission) => dbContext.PackagingSubmissions.Add(submission);

    public void AddFileIssues(Guid fileId, IReadOnlyList<PackagingFileIssue> issues) =>
        dbContext.SubmissionFileIssues.AddRange(issues.Select(issue => new SubmissionFileIssue(fileId, issue)));

    public async Task<Result> SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }
        catch (DbUpdateConcurrencyException)
        {
            return PackagingErrors.ConcurrentChange;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two first uploads for the same submitter and period raced. The unique index is the real guard, and the
            // caller's retry finds the submission the other request created. Or two requests validated the same file,
            // and the other has already recorded what it found.
            return PackagingErrors.ConcurrentChange;
        }
    }
}
