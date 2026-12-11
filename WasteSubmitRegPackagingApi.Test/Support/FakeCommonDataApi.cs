using System.Net;
using System.Text;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// Stands in for epr-common-data-api behind the real <c>CommonDataApiApprovedSubmissionsProvider</c> and its
/// resilience pipeline (<see cref="CommonDataApiTestApp"/>).
/// <list type="bullet">
/// <item>The first <see cref="HangingCalls"/> calls never get an answer, like a service that has stopped responding.</item>
/// <item>Each call after that is answered with the next of <see cref="Statuses"/>, and the last one once they run out.</item>
/// <item>A 200 carries <see cref="Body"/>; with <see cref="StallBody"/>, its headers arrive but the body never finishes.</item>
/// </list>
/// </summary>
public sealed class FakeCommonDataApi : HttpMessageHandler
{
    private int _calls;

    public int HangingCalls { get; init; }

    public IReadOnlyList<HttpStatusCode> Statuses { get; init; } = [HttpStatusCode.OK];

    public string Body { get; init; } = "[]";

    public bool StallBody { get; init; }

    /// <summary>Every call made, the hanging ones included.</summary>
    public int Calls => _calls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        if (call <= HangingCalls)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var answered = call - HangingCalls;
        var status = Statuses[Math.Min(answered, Statuses.Count) - 1];
        var response = new HttpResponseMessage(status);

        if (status == HttpStatusCode.OK)
        {
            response.Content = StallBody
                ? new StreamContent(new NeverEndingStream())
                : new StringContent(Body, Encoding.UTF8, "application/json");
        }
        else if (status != HttpStatusCode.NoContent)
        {
            // An error body the caller must never see.
            response.Content = new StringContent("upstream detail that must not reach the caller");
        }

        return response;
    }

    /// <summary>A response body that never sends a byte and never ends, until the reader gives up.</summary>
    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
