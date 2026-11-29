namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>The contract's answers for the outcomes that are not a fresh success (a fresh one is built by the order flow: 201 with Location).</summary>
public static class IdempotencyAnswers
{
    public static IResult For(GateOutcome outcome) => outcome.Kind switch
    {
        GateKind.Replayed => new Stored(StatusCodes.Status200OK, outcome.Body), // the contract: a replay is a 200 (the stored 201 was the first answer)
        GateKind.InFlight => new WithHeader(
            Results.Problem(type: "urn:pptrade:problem:idempotency-in-flight", title: "The same request is still in progress", statusCode: StatusCodes.Status409Conflict),
            "Retry-After", "1"),
        GateKind.KeyReused => Results.Problem(type: "urn:pptrade:problem:idempotency-key-reused", title: "This Idempotency-Key was used with a different request", statusCode: StatusCodes.Status422UnprocessableEntity),
        GateKind.Rejected => outcome.Problem ?? throw new InvalidOperationException("a rejection carries its problem"),
        _ => throw new InvalidOperationException("a fresh outcome is answered by the command itself"),
    };

    /// <summary>The stored answer, replayed: its body with the status the contract gives a replay, marked `Idempotent-Replayed: true`.</summary>
    private sealed class Stored(int status, string body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            httpContext.Response.Headers["Idempotent-Replayed"] = "true";
            httpContext.Response.ContentType = "application/json";
            await httpContext.Response.WriteAsync(body);
        }
    }

    private sealed class WithHeader(IResult inner, string name, string value) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers[name] = value;
            return inner.ExecuteAsync(httpContext);
        }
    }
}
