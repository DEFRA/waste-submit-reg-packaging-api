namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>Finds an organisation by its 6-digit reference number.</summary>
internal interface IOrganisationLookup
{
    /// <summary>The organisation's id, or null if there is no organisation with that number. Throws if the lookup fails.</summary>
    Task<Guid?> FindIdAsync(string referenceNumber, CancellationToken cancellationToken);
}