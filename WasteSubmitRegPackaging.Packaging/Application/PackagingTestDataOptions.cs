namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// The <c>PackagingTestData</c> section of the configuration: the test-only endpoint that deletes a test organisation's
/// submissions. Off by default.
/// </summary>
internal sealed class PackagingTestDataOptions
{
    /// <summary>Turns the endpoint on, and only where the environment allows it too: see <c>PackagingTestDataEndpoints</c>.</summary>
    public bool DeleteEnabled { get; init; }

    /// <summary>
    /// Where organisations are looked up by reference number: the waste-organisations stub in waste-submit-stubs. It
    /// only knows the test organisations, so only their submissions can be deleted.
    /// </summary>
    public string? WasteOrganisationsBaseUrl { get; init; }
}