using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>
/// The relay's life (E6.6): one ACTIVE relay at a time, by a session-level advisory lock held on a connection of its own (two relays could publish an
/// account's id 6 before its id 5). A relay that does not get the lock is a standby and looks again every few seconds; the lock goes when the connection
/// does, so a crashed relay's standby takes over. The active relay runs rounds: a failed round waits with a growing backoff (a Kafka outage never
/// takes the ledger down; the table just grows), an empty round waits the poll time. A halted relay (a row for a forbidden topic) keeps the lock and idles.
/// </summary>
public sealed class OutboxRelayLoop(string connectionString, IEventPublisher publisher, RelayOptions options, ILogger logger)
{
    private const int LockNamespace = 6005;
    private const int LockKey = 1;
    private volatile bool _halted;

    public bool Halted => _halted;

    public async Task RunAsync(CancellationToken ct)
    {
        var relay = new OutboxRelay(connectionString, publisher, options, logger);
        var outer = options.BackoffStart;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var guard = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString); // closing it really ends the session, so the lock goes with it
                await guard.OpenAsync(ct);
                if (!await TryLockAsync(guard, ct))
                {
                    await Task.Delay(options.StandbyRetry, ct);
                    continue;
                }
                logger.LogInformation("outbox relay is active");
                await RunActiveAsync(relay, guard, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("outbox relay stopped its round ({ErrorType}); trying again", e.GetType().Name);
                try { await Task.Delay(outer, ct); } catch (OperationCanceledException) { return; }
                outer = Next(outer);
            }
        }
    }

    private async Task RunActiveAsync(OutboxRelay relay, NpgsqlConnection guard, CancellationToken ct)
    {
        var backoff = options.BackoffStart;
        var lastReport = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            await StillHoldsLockAsync(guard, ct); // a dead guard connection means the lock is gone: leave, and compete again
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMinutes(1))
            {
                lastReport = DateTime.UtcNow;
                await ReportLagAsync(guard, ct); // also while failing or halted: that is when it matters
            }
            RoundResult round;
            try
            {
                round = await relay.RunOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (NpgsqlException e)
            {
                logger.LogWarning("outbox relay round failed ({ErrorType}); the rows stay unpublished", e.GetType().Name);
                await Task.Delay(backoff, ct);
                backoff = Next(backoff);
                continue;
            }

            if (round.Halted)
            {
                _halted = true;
                while (!ct.IsCancellationRequested) // keeps the lock and keeps reporting; the standby would only halt on the same row
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    if (DateTime.UtcNow - lastReport > TimeSpan.FromMinutes(1))
                    {
                        lastReport = DateTime.UtcNow;
                        await ReportLagAsync(guard, ct);
                    }
                }
                return;
            }
            if (round.Failed)
            {
                await Task.Delay(backoff, ct);
                backoff = Next(backoff);
                continue;
            }
            backoff = options.BackoffStart;
            if (round.Published == 0) await Task.Delay(options.Poll, ct);
        }
    }

    private TimeSpan Next(TimeSpan backoff) => TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, options.BackoffMax.Ticks));

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@ns, @key)", connection);
        command.Parameters.AddWithValue("ns", LockNamespace);
        command.Parameters.AddWithValue("key", LockKey);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task StillHoldsLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = @ns AND objid = @key AND pid = pg_backend_pid() AND granted", connection);
        command.Parameters.AddWithValue("ns", LockNamespace);
        command.Parameters.AddWithValue("key", LockKey);
        if ((long)(await command.ExecuteScalarAsync(ct))! == 0) throw new InvalidOperationException("the relay's lock is gone");
    }

    private async Task ReportLagAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT count(*), coalesce(extract(epoch FROM now() - min(created_at)), 0)::bigint FROM outbox WHERE published_at IS NULL", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct)) logger.LogInformation("outbox relay: {Unpublished} unpublished rows, the oldest {Seconds} seconds old", reader.GetInt64(0), reader.GetInt64(1));
    }
}
