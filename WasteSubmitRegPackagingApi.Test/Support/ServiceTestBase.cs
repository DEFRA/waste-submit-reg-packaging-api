using System.Text.Json;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// The base of every service test on the shared database (<see cref="ServiceFixture"/>): each test is skipped when there
/// is no Docker, and gets clients of the shared host and helpers for reading the answer.
/// </summary>
public abstract class ServiceTestBase(ServiceFixture fixture) : IAsyncLifetime
{
    protected ServiceFixture Fixture { get; } = fixture;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public virtual ValueTask InitializeAsync()
    {
        Assert.SkipWhen(Fixture.SkipReason is not null, Fixture.SkipReason ?? "");
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected HttpClient Client(ProducerUser producer, bool readOnly = false) => Fixture.Client(producer, readOnly);

    protected HttpClient Client(RegulatorUser regulator, bool readOnly = false) => Fixture.Client(regulator, readOnly);

    protected HttpClient Client(IReadOnlyDictionary<string, string>? userHeaders = null, bool readOnly = false) =>
        Fixture.Client(userHeaders, readOnly);

    protected static async Task<JsonDocument> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

    /// <summary>The <c>errorCode</c> of a problem response.</summary>
    protected static async Task<string?> Code(HttpResponseMessage response)
    {
        using var problem = await Json(response);
        return problem.RootElement.GetProperty("errorCode").GetString();
    }
}
