using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>What one round did: how many rows were confirmed and marked, whether a row failed (the round stopped there), whether the relay must halt.</summary>
public sealed record RoundResult(int Published, bool Failed, bool Halted);

/// <summary>
/// One round of the outbox relay (E6.6): take the lowest unpublished rows, send them ONE AT A TIME in id order, mark the confirmed ones.
///  - The batch is "the unpublished rows, lowest id first", never "ids above the last one seen": ids are taken at insert and commit in another order across
///    accounts, so a cursor would skip a row that commits late. (Per account the order is safe: an account's orders are serialized on its row.)
///  - A row is marked only after the broker confirmed it. A crash between the two publishes it again (a duplicate, allowed), never loses it.
///  - The round stops at the first row that fails: later rows stay unpublished, so a refused row is never overtaken (that would reorder its account).
///  - A row for a topic outside the allow-list halts the relay (a bug must be loud, never published and never skipped).
/// Nothing but `published_at` of an outbox row is ever changed. Logs carry counts, ids and exception types only.
/// </summary>
public sealed class OutboxRelay(string connectionString, IEventPublisher publisher, RelayOptions options, ILogger logger)
{
    private static readonly HashSet<string> AllowedTopics = new(StringComparer.Ordinal) { "order-events" };

    public async Task<RoundResult> RunOnceAsync(CancellationToken ct)
    {
        var rows = await TakeBatchAsync(ct);
        if (rows.Count == 0) return new RoundResult(0, false, false);

        var confirmed = new List<long>();
        var failed = false;
        var halted = false;
        try
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested(); // a stopping service sends nothing new; what was confirmed is still marked below
                if (!AllowedTopics.Contains(row.Topic))
                {
                    logger.LogCritical("outbox row {Id} is for a topic the relay may not publish to; the relay is halted", row.Id);
                    halted = true;
                    break;
                }
                try
                {
                    await publisher.PublishAsync(row, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    logger.LogWarning("outbox row {Id} was not delivered ({ErrorType}); it and the rows after it wait", row.Id, e.GetType().Name);
                    failed = true;
                    break;
                }
                confirmed.Add(row.Id);
            }
        }
        finally
        {
            // whatever the broker confirmed is marked, also when the service is stopping (a short bound of its own, not the cancelled token)
            if (confirmed.Count > 0)
            {
                using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await MarkAsync(confirmed, bound.Token);
            }
        }
        return new RoundResult(confirmed.Count, failed, halted);
    }

    private async Task<List<OutboxMessage>> TakeBatchAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT id, topic, key, payload::text FROM outbox WHERE published_at IS NULL ORDER BY id LIMIT @batch", connection);
        command.Parameters.AddWithValue("batch", options.Batch);
        var rows = new List<OutboxMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(OutboxMessage.From(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    private async Task MarkAsync(List<long> ids, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("UPDATE outbox SET published_at = now() WHERE id = ANY(@ids) AND published_at IS NULL", connection);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }
}
