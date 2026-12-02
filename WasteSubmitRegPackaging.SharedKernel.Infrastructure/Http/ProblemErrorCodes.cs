using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;

/// <summary>The names of the fields this service adds to a ProblemDetails error body.</summary>
public static class ProblemFields
{
    /// <summary>The stable, machine-readable code callers switch on.</summary>
    public const string ErrorCode = "errorCode";

    /// <summary>Field validation only: one entry per invalid field, each with its <c>name</c> and <c>errorCode</c>.</summary>
    public const string FieldErrors = "fieldErrors";
}

/// <summary>
/// Gives every 400 an <c>errorCode</c>. A business-rule failure already has one (<see cref="ResultHttpExtensions"/>);
/// this covers the two the framework writes itself:
/// <list type="bullet">
///   <item>field validation: <c>validation-error</c>, with <c>fieldErrors</c> beside the framework's <c>errors</c>;</item>
///   <item>a request that can't be read, for example an unknown enum value: <c>invalid-request</c>.</item>
/// </list>
/// Other statuses are left alone. <see cref="BadRequestProblem"/> describes the result in the OpenAPI document.
/// <para>
/// Two assumptions, both true today and neither checked by anything:
/// <list type="bullet">
///   <item><c>missing</c> is recognised by the framework's own required-field message. A field with
///   <c>[Required(ErrorMessage = ...)]</c> or <c>[Display(Name = ...)]</c> has a different message, and would be
///   reported as <c>invalid</c>.</item>
///   <item>A field's name is the C# property name in camelCase. A request property bound under another name
///   (<c>[FromQuery(Name = ...)]</c>, <c>[JsonPropertyName]</c>) would be reported under the wrong name.</item>
/// </list>
/// </para>
/// </summary>
public static class ProblemErrorCodes
{
    public const string ValidationError = "validation-error";
    public const string InvalidRequest = "invalid-request";

    /// <summary>A required field was not sent.</summary>
    public const string Missing = "missing";

    /// <summary>Any other field rule. Finer codes are for when the API conventions list them.</summary>
    public const string Invalid = "invalid";

    private static readonly RequiredAttribute s_required = new();

    /// <summary>For <c>AddProblemDetails(options => options.CustomizeProblemDetails = ProblemErrorCodes.Add)</c>.</summary>
    public static void Add(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        if (problem.Status != StatusCodes.Status400BadRequest || problem.Extensions.ContainsKey(ProblemFields.ErrorCode))
            return;

        if (problem is not HttpValidationProblemDetails validation)
        {
            problem.Extensions[ProblemFields.ErrorCode] = InvalidRequest;
            return;
        }

        problem.Extensions[ProblemFields.ErrorCode] = ValidationError;
        problem.Extensions[ProblemFields.FieldErrors] = validation.Errors
            .Select(field => new Dictionary<string, string>
            {
                ["name"] = CamelCase(field.Key),
                [ProblemFields.ErrorCode] = IsMissing(field.Key, field.Value) ? Missing : Invalid
            })
            .ToArray();
    }

    /// <summary>
    /// The framework names a field as the C# property ("Form.File"); the JSON name is camelCase ("form.file"). It
    /// assumes the request names the field as the property does: see the class summary.
    /// </summary>
    private static string CamelCase(string field) =>
        string.Join('.', field.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));

    /// <summary>
    /// True when one of the messages is the framework's own required-field message for this field. It assumes the
    /// default message and no display name: see the class summary.
    /// </summary>
    private static bool IsMissing(string field, string[] messages) =>
        messages.Contains(s_required.FormatErrorMessage(field.Split('.')[^1]));
}
