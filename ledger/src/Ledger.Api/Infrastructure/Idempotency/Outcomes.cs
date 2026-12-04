namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>What the command's work decided: commit with this answer, or reject (nothing is stored).</summary>
public abstract record WorkResult
{
    /// <summary>The work succeeded: the answer (HTTP status and JSON body) is stored with the key, in the same transaction.</summary>
    public sealed record Commit(int Status, string Body, Guid? OrderId = null) : WorkResult;

    /// <summary>The command cannot be done (not enough cash, an unknown symbol): the transaction is rolled back, nothing is stored, the key stays free.</summary>
    public sealed record Reject(IResult Problem) : WorkResult;
}

public enum GateKind
{
    /// <summary>The work ran and its answer is stored.</summary>
    Fresh,
    /// <summary>The same key and body were completed before: the stored answer.</summary>
    Replayed,
    /// <summary>The same key is being processed right now.</summary>
    InFlight,
    /// <summary>The same key was used with another body.</summary>
    KeyReused,
    /// <summary>The work refused the command; nothing was stored.</summary>
    Rejected,
}

public sealed record GateOutcome(GateKind Kind, int Status = 0, string Body = "", Guid? OrderId = null, IResult? Problem = null);
