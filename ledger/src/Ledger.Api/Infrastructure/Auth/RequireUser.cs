namespace Ledger.Api.Infrastructure.Auth;

/// <summary>
/// An endpoint filter: the request needs `Authorization: Bearer &lt;token&gt;` with a valid access token (E4.5). The user id is read from the
/// token and put in the request; <see cref="UserOf"/> is the only way a handler learns who the caller is. Anything wrong is one plain 401.
/// </summary>
public sealed class RequireUser(TokenValidator validator) : IEndpointFilter
{
    private const string Key = "pp.user";
    private const string PermissionsKey = "pp.perms";

    public static Guid UserOf(HttpContext http) => (Guid)http.Items[Key]!;

    /// <summary>Whether the token carries this permission in its `perms` claim (ADR-016: permissions, never role names).</summary>
    public static bool HasPermission(HttpContext http, string permission) => http.Items[PermissionsKey] is IReadOnlySet<string> perms && perms.Contains(permission);

    /// <summary>The contract's 403 for a valid token that lacks the permission.</summary>
    public static IResult Forbidden() => Results.Problem(type: "urn:pptrade:problem:forbidden", title: "You are not allowed to do this", statusCode: StatusCodes.Status403Forbidden);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var caller = await validator.ValidateCallerAsync(BearerToken(http.Request.Headers.Authorization), http.RequestAborted);
        if (caller is null)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Problem(type: "urn:pptrade:problem:unauthorized", title: "Sign in required", statusCode: StatusCodes.Status401Unauthorized);
        }
        http.Items[Key] = caller.UserId;
        http.Items[PermissionsKey] = caller.Permissions;
        return await next(context);
    }

    /// <summary>The token of exactly one `Bearer` header, or null.</summary>
    internal static string? BearerToken(Microsoft.Extensions.Primitives.StringValues header)
    {
        if (header.Count != 1 || header[0] is not { } value) return null;
        const string scheme = "Bearer ";
        if (!value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var token = value[scheme.Length..].Trim();
        return token.Length == 0 || token.Contains(' ') ? null : token;
    }
}
