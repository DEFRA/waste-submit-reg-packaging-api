using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using WasteSubmitRegPackaging.Packaging.Application;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Looks organisations up in waste-organisations, which is a stub until the real service has this route. Only the id is
/// read, because the other fields are still changing.
/// </summary>
internal sealed class WasteOrganisationsLookup(HttpClient httpClient, IOptions<PackagingTestDataOptions> options)
    : IOrganisationLookup
{
    public async Task<Guid?> FindIdAsync(string referenceNumber, CancellationToken cancellationToken)
    {
        var baseUrl = options.Value.WasteOrganisationsBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("PackagingTestData:WasteOrganisationsBaseUrl is not set.");

        using var response = await httpClient.GetAsync(
            $"{baseUrl.TrimEnd('/')}/organisations/{Uri.EscapeDataString(referenceNumber)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        var organisation = await response.Content.ReadFromJsonAsync<Organisation>(cancellationToken);
        return organisation?.OrganisationId
               ?? throw new InvalidOperationException("The organisation lookup answered with no organisation.");
    }

    private sealed record Organisation([property: JsonRequired] Guid OrganisationId);
}