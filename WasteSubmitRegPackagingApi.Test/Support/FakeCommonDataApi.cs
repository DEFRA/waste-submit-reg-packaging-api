using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// Stands in for epr-common-data-api behind the real <c>CommonDataApiApprovedSubmissionsProvider</c> and its
/// resilience pipeline (<see cref="CommonDataApiTestApp"/>).
/// <list type="bullet">
/// <item>The first <see cref="HangingCalls"/> calls never get an answer, like a service that has stopped responding.</item>
/// <item>Each call after that is answered with the next of <see cref="Statuses"/>, and the last one once they run out.</item>
/// <item>A 200 carries <see cref="Body"/>; with <see cref="StallBody"/>, its headers arrive but the body never finishes.</item>
/// <item>With <see cref="HoldAnswers"/>, every answer waits until <see cref="Release"/>, like a slow Synapse query.</item>
/// <item>Every answer carries <see cref="CacheControl"/>, as epr-common-data-api sends <c>max-age=3600</c>.</item>
/// </list>
/// A call whose cancellation token fires while it waits fails, as a cancelled request would, and is counted in
/// <see cref="CancelledCalls"/>.
/// </summary>
public sealed class FakeCommonDataApi : HttpMessageHandler
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstCallCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;
    private int _cancelledCalls;

    public int HangingCalls { get; init; }

    public bool HoldAnswers { get; init; }

    public string? CacheControl { get; init; }

    public IReadOnlyList<HttpStatusCode> Statuses { get; init; } = [HttpStatusCode.OK];

    public string Body { get; init; } = "[]";

    public bool StallBody { get; init; }

    /// <summary>Every call made, the hanging ones included.</summary>
    public int Calls => _calls;

    /// <summary>The calls cancelled while waiting for their answer.</summary>
    public int CancelledCalls => _cancelledCalls;

    public Task FirstCallStarted => _firstCallStarted.Task;

    public Task FirstCallCancelled => _firstCallCancelled.Task;

    /// <summary>Lets every held answer go, and every answer after it.</summary>
    public void Release() => _release.TrySetResult();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        _firstCallStarted.TrySetResult();
        try
        {
            if (call <= HangingCalls)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (HoldAnswers)
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancelledCalls);
            _firstCallCancelled.TrySetResult();
            throw;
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

        if (CacheControl is not null)
        {
            response.Headers.CacheControl = CacheControlHeaderValue.Parse(CacheControl);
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
