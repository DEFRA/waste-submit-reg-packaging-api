using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;

/// <summary>
/// A 400 as the OpenAPI document describes it, so a client generated from the contract can read
/// <see cref="ErrorCode"/> and <see cref="FieldErrors"/>. The response itself is written as ProblemDetails with these
/// as extension fields (<see cref="ProblemErrorCodes"/> and <see cref="ResultHttpExtensions"/>); this type only gives
/// them a place in the contract, and must be kept in step with those two.
/// </summary>
public sealed class BadRequestProblem : HttpValidationProblemDetails
{
    [Description(
        "What was wrong, as a stable code to switch on: validation-error (see fieldErrors), invalid-request " +
        "(the request couldn't be read, for example an unknown enum value), or a business rule's own code.")]
    public required string ErrorCode { get; init; }

    [Description("With validation-error only: each invalid field. Not sent when the request couldn't be read.")]
    public IReadOnlyList<FieldError>? FieldErrors { get; init; }
}

public sealed class FieldError
{
    [Description("The field, as the request names it, for example submitterType.")]
    public required string Name { get; init; }

    [Description("missing when a required field wasn't sent, otherwise invalid.")]
    public required string ErrorCode { get; init; }
}

public static class BadRequestProblemExtensions
{
    /// <summary>Lists the 400 in the OpenAPI document with its <c>errorCode</c> and <c>fieldErrors</c>.</summary>
    public static RouteHandlerBuilder ProducesBadRequestProblem(this RouteHandlerBuilder builder) =>
        builder.Produces<BadRequestProblem>(StatusCodes.Status400BadRequest, "application/problem+json");
}
