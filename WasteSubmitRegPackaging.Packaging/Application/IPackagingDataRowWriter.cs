namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>Writes a file's rows to <c>pkg_packaging_data_row</c>.</summary>
internal interface IPackagingDataRowWriter
{
    /// <summary>
    /// Replaces the rows held for the file with these, in the database transaction that is open. Returns how many
    /// were written.
    /// </summary>
    Task<int> ReplaceAsync(Guid fileId, IAsyncEnumerable<PackagingDataRow> rows, CancellationToken cancellationToken);
}
