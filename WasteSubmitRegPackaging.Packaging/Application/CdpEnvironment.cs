namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// The CDP environment this instance runs in, such as <c>dev</c> or <c>prod</c>, from the <c>ENVIRONMENT</c> variable.
/// Null where it isn't set.
///
/// Read from the variable itself, never from the configuration: there, <c>ENVIRONMENT</c> is also what .NET calls
/// <c>ASPNETCORE_ENVIRONMENT</c>, so one could be taken for the other.
/// </summary>
internal sealed record CdpEnvironment(string? Name)
{
    public static CdpEnvironment Current() => new(Environment.GetEnvironmentVariable("ENVIRONMENT"));
}