using System.ComponentModel;

namespace WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;

/// <summary>
/// The response wrapper for every endpoint that returns a list: <c>{ "items": [...] }</c>, never a bare array, so
/// paging fields can be added beside <see cref="Items"/> later without breaking callers.
/// </summary>
public sealed class ItemsResponse<T>
{
    [Description("The results.")]
    public required IReadOnlyList<T> Items { get; init; }
}

public static class ItemsResponse
{
    public static ItemsResponse<T> Of<T>(IReadOnlyList<T> items) => new() { Items = items };
}
