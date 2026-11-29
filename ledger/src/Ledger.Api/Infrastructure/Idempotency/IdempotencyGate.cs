using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>
/// Runs a command at most once per (account, key) (E6.4). Everything happens in ONE transaction: the key row, the work (the order, the fill,
/// the ledger entries) and the stored answer, so a crash leaves all of it or none, and a retry can never order twice.
///
/// An advisory lock on the account and key is tried first: when another request holds it the key is in flight (409), without waiting.
/// With the lock held the key is looked up: a row with another request hash is a reused key, a completed row with the same hash is
/// replayed from storage, a row older than 24 hours is replaced. Otherwise the row is inserted and the work runs inside the transaction.
/// A work that rejects the command rolls everything back, so the key stays free. The primary key of `idempotency_keys` is the backstop
/// if the lock were ever bypassed. (Two different keys can share a lock hash: a spurious, retryable 409, never a wrong answer.)
/// </summary>
public static class IdempotencyGate
{
    private sealed class Existing
    {
        public string RequestHash { get; set; } = "";
        public string Status { get; set; } = "";
        public int? ResponseStatus { get; set; }
        public string? ResponseBody { get; set; }
        public Guid? OrderId { get; set; }
        public bool Expired { get; set; }
    }

    private sealed class Stored
    {
        public string Body { get; set; } = "";
    }

    public static async Task<GateOutcome> RunAsync(LedgerDbContext db, Guid account, string key, string requestHash, Func<LedgerDbContext, Task<WorkResult>> work, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var locked = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({account.ToString()} || ':' || {key}, 0)) AS \"Value\"").SingleAsync(ct);
        if (!locked) return new GateOutcome(GateKind.InFlight); // the transaction is disposed: nothing was changed

        var rows = await db.Database.SqlQuery<Existing>($"""
            SELECT request_hash AS "RequestHash", status AS "Status", response_status AS "ResponseStatus", response_body::text AS "ResponseBody",
                   order_id AS "OrderId", (created_at < now() - interval '24 hours') AS "Expired"
            FROM idempotency_keys WHERE account_id = {account} AND key = {key}
            """).ToListAsync(ct);
        if (rows.Count > 0)
        {
            var existing = rows[0];
            if (existing.Expired)
            {
                await db.Database.ExecuteSqlAsync($"DELETE FROM idempotency_keys WHERE account_id = {account} AND key = {key}", ct); // a key lives 24 hours
            }
            else if (existing.RequestHash != requestHash)
            {
                return new GateOutcome(GateKind.KeyReused);
            }
            else if (existing.Status == "completed" && existing.ResponseStatus is { } status && existing.ResponseBody is { } body)
            {
                return new GateOutcome(GateKind.Replayed, status, body, existing.OrderId);
            }
            else
            {
                return new GateOutcome(GateKind.InFlight); // an unfinished row cannot be seen by anybody else (it is in an open transaction), so this is only a safety net
            }
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES ({account}, {key}, {requestHash}, 'in_progress')
            """, ct);

        var result = await work(db);
        switch (result)
        {
            case WorkResult.Reject reject:
                await tx.RollbackAsync(ct); // nothing is stored, the key stays free
                return new GateOutcome(GateKind.Rejected, Problem: reject.Problem);
            case WorkResult.Commit commit:
                // the stored answer is what a replay returns: read back as the database keeps it, so a fresh answer and a replay are identical
                var stored = await db.Database.SqlQuery<Stored>($"""
                    UPDATE idempotency_keys
                    SET status = 'completed', order_id = {commit.OrderId}, response_status = {commit.Status}, response_body = {commit.Body}::jsonb, completed_at = now()
                    WHERE account_id = {account} AND key = {key}
                    RETURNING response_body::text AS "Body"
                    """).ToListAsync(ct);
                await tx.CommitAsync(ct);
                return new GateOutcome(GateKind.Fresh, commit.Status, stored[0].Body, commit.OrderId);
            default:
                throw new InvalidOperationException("unknown work result");
        }
    }
}
