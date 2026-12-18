using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using WasteSubmitRegPackagingApi.Obligations.Services;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Obligations;

/// <summary>
/// SUB-491: the provider caches epr-common-data-api's answers, so Manage Obligations' retry after CDP's 60 second
/// limit is answered without another slow call.
/// </summary>
public class CommonDataApiCacheTest
{
    private static readonly Guid SubmitterId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    /// <summary>A cache of its own for each provider, so no test sees another's answers.</summary>
    public static HybridCache NewCache() =>
        new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();

    private static CommonDataApiApprovedSubmissionsProvider CreateProvider(GatedCommonDataApi commonDataApi) =>
        new(new HttpClient(commonDataApi) { BaseAddress = new Uri("https://common-data-api.test/api/submissions/") }, NewCache());

    [Fact]
    public async Task A_repeat_call_is_answered_from_the_cache()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new GatedCommonDataApi();
        commonDataApi.Answer();
        var provider = CreateProvider(commonDataApi);

        await provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);
        await provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);
        await provider.GetProducerMaterialTotalsAsync(2024, SubmitterId, cancellationToken);
        await provider.GetProducerMaterialTotalsAsync(2024, SubmitterId, cancellationToken);

        Assert.Equal(2, commonDataApi.Calls);
    }

    [Fact]
    public async Task Each_year_and_submitter_is_cached_separately()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new GatedCommonDataApi();
        commonDataApi.Answer();
        var provider = CreateProvider(commonDataApi);

        await provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);
        await provider.GetProducerMaterialTotalsBySubmitterAsync(2025, cancellationToken);
        await provider.GetProducerMaterialTotalsAsync(2024, SubmitterId, cancellationToken);
        await provider.GetProducerMaterialTotalsAsync(2024, Guid.NewGuid(), cancellationToken);

        Assert.Equal(4, commonDataApi.Calls);
    }

    [Fact]
    public async Task A_call_that_arrives_while_the_first_is_running_waits_for_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new GatedCommonDataApi();
        var provider = CreateProvider(commonDataApi);

        var first = provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);
        await commonDataApi.FirstCallStarted.WaitAsync(cancellationToken);
        var second = provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);
        commonDataApi.Answer();

        await Task.WhenAll(first, second);
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Fact]
    public async Task The_call_finishes_and_is_cached_after_the_caller_gives_up()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new GatedCommonDataApi();
        var provider = CreateProvider(commonDataApi);
        using var caller = new CancellationTokenSource();

        // As Manage Obligations' request is cut off by CDP's 60 second limit.
        var cutOff = provider.GetProducerMaterialTotalsBySubmitterAsync(2024, caller.Token);
        await commonDataApi.FirstCallStarted.WaitAsync(cancellationToken);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cutOff);

        commonDataApi.Answer();
        var retry = await provider.GetProducerMaterialTotalsBySubmitterAsync(2024, cancellationToken);

        Assert.Single(retry.Items);
        Assert.Equal(1, commonDataApi.Calls);
    }

    /// <summary>
    /// Stands in for epr-common-data-api: every call waits until <see cref="Answer"/>, then gets one submitter.
    /// A call whose cancellation token fires while it waits fails, as a real cancelled request would.
    /// </summary>
    private sealed class GatedCommonDataApi : HttpMessageHandler
    {
        private const string OneRow = """
            [{ "submitterType": "DirectRegistrant", "submitterId": "11111111-1111-4111-8111-111111111111", "organisationId": "11111111-1111-4111-8111-111111111111", "packagingMaterial": "PL", "packagingMaterialWeightKg": 100 }]
            """;

        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => _calls;

        public Task FirstCallStarted => _firstCallStarted.Task;

        public void Answer() => _answer.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            _firstCallStarted.TrySetResult();
            await _answer.Task.WaitAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OneRow, Encoding.UTF8, "application/json") };
        }
    }
}
