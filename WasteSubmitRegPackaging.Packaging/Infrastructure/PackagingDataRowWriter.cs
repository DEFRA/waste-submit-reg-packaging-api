using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using WasteSubmitRegPackaging.Packaging.Application;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Writes rows with Postgres's binary COPY, which takes a large file's rows as a stream. It uses the DbContext's
/// connection, so the rows are part of whatever transaction the caller has open on it.
/// </summary>
internal sealed class PackagingDataRowWriter(PackagingDbContext dbContext) : IPackagingDataRowWriter
{
    // The column names are constants of this code, never input.
    private static readonly string s_copy =
        $"COPY pkg_packaging_data_row (submission_file_id, row_number, {string.Join(", ", PackagingDataFile.Columns.Select(column => column.Name))}) " +
        "FROM STDIN (FORMAT BINARY)";

    public async Task<int> ReplaceAsync(
        Guid fileId, IAsyncEnumerable<PackagingDataRow> rows, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"DELETE FROM pkg_packaging_data_row WHERE submission_file_id = {fileId}", cancellationToken);

        var connection = (NpgsqlConnection)dbContext.Database.GetDbConnection();
        var count = 0;

        await using var importer = await connection.BeginBinaryImportAsync(s_copy, cancellationToken);

        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            await importer.StartRowAsync(cancellationToken);
            await importer.WriteAsync(fileId, NpgsqlDbType.Uuid, cancellationToken);
            await importer.WriteAsync(row.RowNumber, NpgsqlDbType.Integer, cancellationToken);

            foreach (var value in row.Values)
            {
                // The reader gives each value in its column's type.
                switch (value)
                {
                    case null:
                        await importer.WriteNullAsync(cancellationToken);
                        break;
                    case int number:
                        await importer.WriteAsync(number, NpgsqlDbType.Integer, cancellationToken);
                        break;
                    case long number:
                        await importer.WriteAsync(number, NpgsqlDbType.Bigint, cancellationToken);
                        break;
                    default:
                        await importer.WriteAsync((string)value, NpgsqlDbType.Text, cancellationToken);
                        break;
                }
            }

            count++;
        }

        await importer.CompleteAsync(cancellationToken);
        return count;
    }
}
