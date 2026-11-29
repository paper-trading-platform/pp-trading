using System.Text.Json;
using Ledger.Api.Infrastructure;
using Ledger.Api.Infrastructure.Idempotency;
using Ledger.Api.Infrastructure.Persistence;
using Ledger.Tests.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger.Tests.Idempotency;

/// <summary>E6.4 review findings: real contention, the primary-key backstop, an aborted transaction, the stored answer, the hash.</summary>
[Collection(PostgresCollection.Name)]
public class IdempotencyHardeningTests(PostgresFixture pg)
{
    private sealed class Db(string connectionString, Guid account)
    {
        public string ConnectionString { get; } = connectionString;
        public Guid Account { get; } = account;
        public LedgerDbContext NewContext() => new(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(ConnectionString).Options);

        public async Task<long> CountAsync(string sql)
        {
            await using var c = new NpgsqlConnection(ConnectionString);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
    }

    private async Task<Db> NewDbAsync()
    {
        var cs = await pg.NewDatabaseAsync();
        await LedgerDatabase.MigrateAsync(cs);
        var db = new Db(cs, Guid.NewGuid());
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO accounts (id, cash_micro, reserved_micro, version) VALUES (@id, 100000000000, 0, 0)", c);
        cmd.Parameters.AddWithValue("id", db.Account);
        await cmd.ExecuteNonQueryAsync();
        return db;
    }

    private static Func<LedgerDbContext, Task<WorkResult>> OrderWork(Guid account) => async ctx =>
    {
        var id = Guid.NewGuid();
        await ctx.Database.ExecuteSqlAsync($"INSERT INTO orders (id, account_id, symbol, side, type, status, quantity) VALUES ({id}, {account}, 'BTCUSDT', 'buy', 'market', 'rejected', 100000000)");
        return new WorkResult.Commit(201, $"{{\"orderId\":\"{id}\"}}", id);
    };

    private static async Task<GateOutcome> RunAsync(Db db, string key, string hash, Func<LedgerDbContext, Task<WorkResult>> work)
    {
        await using var ctx = db.NewContext();
        return await IdempotencyGate.RunAsync(ctx, db.Account, key, hash, work);
    }

    [Fact]
    public async Task While_the_winner_is_inside_its_work_all_24_others_are_in_flight_and_after_it_they_replay()
    {
        var db = await NewDbAsync();
        var runs = 0;
        var inside = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var winner = Task.Run(() => RunAsync(db, "key-number-1", "hash-a", async ctx =>
        {
            Interlocked.Increment(ref runs);
            inside.SetResult();
            await release.Task;
            return await OrderWork(db.Account)(ctx);
        }));
        await inside.Task;
        var others = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => RunAsync(db, "key-number-1", "hash-a", ctx =>
        {
            Interlocked.Increment(ref runs);
            return OrderWork(db.Account)(ctx);
        }))));
        Assert.All(others, o => Assert.Equal(GateKind.InFlight, o.Kind)); // real contention: every duplicate saw the winner inside its work
        release.SetResult();
        var done = await winner;
        Assert.Equal(GateKind.Fresh, done.Kind);
        var after = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account)))));
        Assert.All(after, o =>
        {
            Assert.Equal(GateKind.Replayed, o.Kind);
            Assert.Equal(done.Body, o.Body);
        });
        Assert.Equal(1, runs);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
    }

    [Fact]
    public async Task If_the_lock_were_bypassed_the_primary_key_still_stops_the_second_request_and_it_is_in_flight_not_an_error()
    {
        var db = await NewDbAsync();
        var inside = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var first = Task.Run(() => RunAsync(db, "key-number-1", "hash-a", async ctx =>
        {
            inside.SetResult();
            await release.Task;
            return await OrderWork(db.Account)(ctx);
        }));
        await inside.Task;
        await using var ctx2 = db.NewContext();
        var second = IdempotencyGate.RunAsync(ctx2, db.Account, "key-number-1", "hash-a", OrderWork(db.Account), takeLock: false); // its insert waits for the first one's
        await Task.Delay(300);
        release.SetResult();
        Assert.Equal(GateKind.InFlight, (await second).Kind);
        Assert.Equal(GateKind.Fresh, (await first).Kind);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
    }

    [Fact]
    public async Task A_work_that_swallows_a_database_error_and_goes_on_stores_nothing_and_a_rejection_after_one_is_fine()
    {
        var db = await NewDbAsync();
        static async Task Swallowed(LedgerDbContext ctx, Guid account)
        {
            try
            {
                await ctx.Database.ExecuteSqlAsync($"INSERT INTO orders (id, account_id, symbol, side, type, status, quantity) VALUES ({Guid.NewGuid()}, {account}, 'X', 'nonsense', 'market', 'rejected', 1)");
            }
            catch (Exception)
            {
                // swallowed: the work goes on as if nothing happened
            }
        }
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(db, "key-number-1", "hash-a", async ctx =>
        {
            await Swallowed(ctx, db.Account);
            return new WorkResult.Commit(201, "{}", null);
        }));
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        var rejected = await RunAsync(db, "key-number-2", "hash-a", async ctx =>
        {
            await Swallowed(ctx, db.Account);
            return new WorkResult.Reject(Results.Problem(statusCode: 422, title: "no"));
        });
        Assert.Equal(GateKind.Rejected, rejected.Kind);
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
    }

    [Fact]
    public async Task The_stored_answer_is_the_same_on_replay_whatever_the_json_looks_like()
    {
        var db = await NewDbAsync();
        const string body = "{\"z\":1,\"a\":\"0.10000000\",\"n\":1e2,\"u\":\"caf\\u00e9\",\"nested\":{\"b\":[3,2,1],\"a\":null}}";
        var fresh = await RunAsync(db, "key-number-1", "hash-a", _ => Task.FromResult<WorkResult>(new WorkResult.Commit(201, body, null)));
        var replay = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(fresh.Body, replay.Body);
        Assert.Contains("\"0.10000000\"", replay.Body); // a money string keeps its digits
    }

    [Fact]
    public void The_operation_is_part_of_the_hash_so_a_key_cannot_replay_the_answer_of_another_endpoint()
    {
        var body = JsonDocument.Parse("{\"a\":1}").RootElement;
        Assert.NotEqual(RequestHasher.Hash("POST /orders", body), RequestHasher.Hash("POST /orders/9a8b7c6d/cancel", body));
    }

    [Fact]
    public void A_string_with_a_lone_surrogate_hashes_without_throwing_and_differently_from_another_string()
    {
        string H(string json) => RequestHasher.Hash("POST /orders", JsonDocument.Parse(json).RootElement);
        var a = H("{\"s\":\"\\ud800\"}");
        Assert.NotEqual(a, H("{\"s\":\"\\ud801\"}"));
        Assert.NotEqual(a, H("{\"s\":\"x\"}"));
    }
}
