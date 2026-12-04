using System.Text.Json;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>
/// The write side of the outbox (E6.5): an event is a row in the same transaction as the change it describes; nothing here talks to Kafka (the relay
/// is E6.6). `order-events` events carry a `sequence` that is the outbox row's own id (contracts/events/VERSIONING.md), so the id is taken first and the
/// payload written once with it: the row is never updated.
/// </summary>
public static class OutboxWriter
{
    private sealed class Next
    {
        public long Id { get; set; }
    }

    /// <summary>Takes the next outbox id (the identity sequence), so the payload can carry it.</summary>
    public static async Task<long> NextIdAsync(LedgerDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<Next>($"SELECT nextval(pg_get_serial_sequence('outbox', 'id')) AS \"Id\"").ToListAsync(ct)).Single().Id;

    public static Task<int> InsertAsync(LedgerDbContext db, long id, string topic, string key, string payloadJson, CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO outbox (id, topic, key, payload) VALUES ({id}, {topic}, {key}, {payloadJson}::jsonb)
        """, ct);

    public static string Json(object value) => JsonSerializer.Serialize(value);
}
