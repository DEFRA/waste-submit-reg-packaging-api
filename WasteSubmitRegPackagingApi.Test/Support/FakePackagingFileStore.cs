using System.Collections.Concurrent;
using System.Text;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// Stands in for S3: every file has the same content. By default, a file that passes validation. The first
/// <paramref name="failures"/> reads fail.
/// </summary>
internal sealed class FakePackagingFileStore(string content = FakePackagingFileStore.PassingCsv, int failures = 0)
    : IPackagingFileStore
{
    public const string Columns =
        "organisation_id,subsidiary_id,organisation_size,submission_period,packaging_activity,packaging_type," +
        "packaging_class,packaging_material,packaging_material_subtype,from_country,to_country," +
        "packaging_material_weight,packaging_material_units,transitional_packaging_units,ram_rag_rating";

    public const string PassingCsv =
        Columns + "\n" +
        "100001,,L,2025-H2,SO,HH,P1,PL,,,,2500,,,R\n" +
        "100001,SUB1,L,2025-H2,SO,HDC,,GL,,EN,SC,12,3400,,\n" +
        "100001,SUB2,S,2025-H1,IM,NH,P2,OT,Cork,WS,NI,34,5600,78,G\n";

    private readonly ConcurrentQueue<StoredFile> _read = new();
    private int _reads;

    /// <summary>What the file holds. A test changes it to stand for a file that is different when it is read again.</summary>
    public string Content { get; set; } = content;

    public List<StoredFile> TakeRead()
    {
        var read = new List<StoredFile>();
        while (_read.TryDequeue(out var file))
            read.Add(file);
        return read;
    }

    public Task<Stream> OpenReadAsync(StoredFile file, CancellationToken cancellationToken)
    {
        _read.Enqueue(file);
        return Interlocked.Increment(ref _reads) <= failures
            ? throw new IOException("S3 can't be reached.")
            : Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Content)));
    }
}
