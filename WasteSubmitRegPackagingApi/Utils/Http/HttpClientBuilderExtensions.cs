using Meziantou.Framework.Http.Caching;
using Meziantou.Framework.Http.Caching.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace WasteSubmitRegPackagingApi.Utils.Http;

/// <summary>
/// The resilience pipeline Manage Obligations (waste-obligations) puts on its downstream clients: an overall
/// timeout, retries for transient failures, and a timeout on each attempt. The values come from the
/// <see cref="HttpStandardResilienceOptions"/> named after the client's config section.
/// </summary>
public static class HttpClientBuilderExtensions
{
    public static IHttpClientBuilder AddResiliencePipeline(this IHttpClientBuilder httpClientBuilder, string name)
    {
        httpClientBuilder.AddResilienceHandler(
            name,
            (builder, context) =>
            {
                var options = context.ServiceProvider
                    .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
                    .Get(name);

                builder
                    .AddTimeout(options.TotalRequestTimeout)
                    .AddRetry(options.Retry)
                    .AddTimeout(options.AttemptTimeout);
            });

        // The pipeline's timeouts end the wait for the response headers. HttpClient then reads the body outside the
        // pipeline, so its own timeout is set to the same total as a backstop for a body that never finishes.
        // Manage Obligations sets it to infinite instead, which leaves that case without a timeout.
        return httpClientBuilder.ConfigureHttpClient((serviceProvider, httpClient) =>
            httpClient.Timeout = serviceProvider
                .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
                .Get(name)
                .TotalRequestTimeout.Timeout);
    }

    /// <summary>The largest response kept. A whole year from epr-common-data-api is a few MB, over the package's 5 MB default.</summary>
    public const long MaximumCachedResponseBytes = 64 * 1024 * 1024;

    /// <summary>
    /// The most the cache holds in total. Stale answers stay until replaced, so they can be revalidated, so without a
    /// limit the cache would only grow; past it, the least recently used answers go first.
    /// </summary>
    public const long MaximumCacheBytes = 256 * 1024 * 1024;

    /// <summary>
    /// Caches the client's GET responses as the downstream service's cache headers say (SUB-491), with
    /// Meziantou.Framework.Http.Caching: for its max-age, revalidating with ETag or Last-Modified once stale. Add it
    /// before <see cref="AddResiliencePipeline"/>: a cached answer then skips the pipeline, and a call's retries and
    /// timeouts happen inside the one call that concurrent callers share.
    /// </summary>
    /// <remarks>
    /// The cache does not keep a call going after its caller gives up: the caller's cancellation token cancels it.
    /// A caller that needs the call to finish regardless passes it no token, as
    /// <see cref="Obligations.Services.CommonDataApiApprovedSubmissionsProvider"/> does.
    /// </remarks>
    public static IHttpClientBuilder AddHttpCaching(this IHttpClientBuilder httpClientBuilder)
    {
        httpClientBuilder.Services.TryAddSingleton(TimeProvider.System);

        // One store for the app: IHttpClientFactory replaces a client's handlers every couple of minutes, and the
        // answers must outlive them.
        httpClientBuilder.Services.TryAddSingleton<IHttpCacheStore>(_ =>
            new InMemoryHttpCacheStore(new HttpCacheStoreLimits { MaximumTotalSize = MaximumCacheBytes }));

        return httpClientBuilder.AddHttpMessageHandler(serviceProvider => new HttpCachingDelegateHandler(
            serviceProvider.GetRequiredService<IHttpCacheStore>(),
            new HttpCachingOptions
            {
                TimeProvider = serviceProvider.GetRequiredService<TimeProvider>(),
                // One cache answers every caller of this service, so it follows a shared cache's rules: s-maxage wins
                // over max-age, and a response marked private is not kept.
                IsSharedCache = true,
                // Callers asking for the same URL while a call is running wait for it rather than starting another.
                CoalesceRequests = true,
                // An error is never kept, even one sent with a max-age.
                ShouldCacheResponse = response => response.IsSuccessStatusCode,
                MaximumResponseSize = MaximumCachedResponseBytes
            }));
    }
}
