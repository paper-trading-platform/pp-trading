using Ledger.Api.Infrastructure.Persistence;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>
/// Runs a command at most once per (account, key) (E6.4). Everything happens in ONE transaction: the key row, the work (the order, the fill,
/// the ledger entries) and the stored answer, so a crash leaves all of it or none, and a retry can never order twice.
///
/// An advisory lock on the account and key is tried first: when another request holds it the key is in flight (409), without waiting.
/// With the lock held the key is looked up: a row with another request hash is a reused key, a completed row with the same hash is
/// replayed from storage, a row older than 24 hours is replaced. Otherwise the row is inserted and the work runs inside the transaction.
/// A work that rejects the command rolls everything back, so the key stays free. A work must not swallow a database error and go on: the
/// transaction is then aborted and the commit fails (everything is rolled back, a 500); it may return a rejection after one. The primary key of `idempotency_keys` is the backstop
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

    /// <summary>Namespace of the advisory lock (the first of its two integers), so it cannot collide with another user of advisory locks.</summary>
    private const int LockNamespace = 6004;

    /// <summary>
    /// What the stored row for this key says: KeyReused, Replayed, InFlight (an unfinished row, a safety net), or null when there is none or
    /// it is older than 24 hours (then it is deleted when `deleteExpired` is set, and the key is fresh).
    /// </summary>
    private static async Task<GateOutcome?> LookupAsync(LedgerDbContext db, Guid account, string key, string requestHash, CancellationToken ct, bool deleteExpired = false)
    {
        var rows = await db.Database.SqlQuery<Existing>($"""
            SELECT request_hash AS "RequestHash", status AS "Status", response_status AS "ResponseStatus", response_body::text AS "ResponseBody",
                   order_id AS "OrderId", (created_at < now() - interval '24 hours') AS "Expired"
            FROM idempotency_keys WHERE account_id = {account} AND key = {key}
            """).ToListAsync(ct);
        if (rows.Count == 0) return null;
        var existing = rows[0];
        if (existing.Expired)
        {
            if (deleteExpired) await db.Database.ExecuteSqlAsync($"DELETE FROM idempotency_keys WHERE account_id = {account} AND key = {key}", ct); // a key lives 24 hours
            return new GateOutcome(GateKind.Fresh); // "no usable row": the caller goes on
        }
        if (existing.RequestHash != requestHash) return new GateOutcome(GateKind.KeyReused);
        if (existing.Status == "completed" && existing.ResponseStatus is { } status && existing.ResponseBody is { } body)
        {
            return new GateOutcome(GateKind.Replayed, status, body, existing.OrderId);
        }
        return new GateOutcome(GateKind.InFlight); // an unfinished row cannot be seen by anybody else (it is in an open transaction), so this is only a safety net
    }

    public static Task<GateOutcome> RunAsync(LedgerDbContext db, Guid account, string key, string requestHash, Func<LedgerDbContext, Task<WorkResult>> work, CancellationToken ct = default) =>
        RunAsync(db, account, key, requestHash, work, takeLock: true, ct);

    /// <summary>`takeLock: false` exists only so that a test can prove the primary key is the backstop when the lock is bypassed.</summary>
    internal static async Task<GateOutcome> RunAsync(LedgerDbContext db, Guid account, string key, string requestHash, Func<LedgerDbContext, Task<WorkResult>> work, bool takeLock, CancellationToken ct = default)
    {
        // READ COMMITTED on purpose: each statement takes a fresh snapshot after the lock, so a request that gets the lock right after
        // another committed sees that commit. (A role default of REPEATABLE READ would break that argument, hence the explicit level.)
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        // A completed key is immutable once committed, so it is looked up before the lock: a replay (or a reused key) never waits for, or is
        // refused by, another request that is only reading the same key.
        var early = await LookupAsync(db, account, key, requestHash, ct);
        if (early is not null && early.Kind != GateKind.Fresh) return early;

        if (takeLock)
        {
            var locked = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({LockNamespace}, hashtext({account.ToString()} || ':' || {key})) AS \"Value\"").SingleAsync(ct);
            if (!locked) return new GateOutcome(GateKind.InFlight); // the transaction is disposed: nothing was changed
        }

        // with the lock held the answer is final (the one that held it may have committed since the first look)
        var settled = await LookupAsync(db, account, key, requestHash, ct, deleteExpired: true);
        if (settled is not null && settled.Kind != GateKind.Fresh) return settled;

        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES ({account}, {key}, {requestHash}, 'in_progress')
                """, ct);
        }
        catch (Exception e) when (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new GateOutcome(GateKind.InFlight); // somebody else holds the key (the lock was bypassed): the same as in flight, and retryable
        }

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
