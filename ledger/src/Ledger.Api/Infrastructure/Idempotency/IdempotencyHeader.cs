using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;

namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>The `Idempotency-Key` header: exactly one value, 8 to 128 characters of `A-Za-z0-9_-` (the contract's parameter).</summary>
public static partial class IdempotencyHeader
{
    public const string Name = "Idempotency-Key";

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,128}\z")]
    private static partial Regex Pattern();

    public static bool TryRead(StringValues header, out string key)
    {
        key = "";
        if (header.Count != 1 || header[0] is not { } value || !Pattern().IsMatch(value)) return false;
        key = value;
        return true;
    }

    /// <summary>The 400 problem for a missing or bad key.</summary>
    public static IResult Refusal(HttpContext http) => Results.Problem(
        type: "urn:pptrade:problem:validation", title: "The request is not valid", statusCode: StatusCodes.Status400BadRequest, instance: http.Request.Path,
        detail: "One or more fields are invalid.",
        extensions: new Dictionary<string, object?> { ["errors"] = new Dictionary<string, string[]> { [Name] = ["is required: 8 to 128 characters from A-Z, a-z, 0-9, _ and -"] } });
}
