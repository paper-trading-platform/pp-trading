using Ledger.Api.Infrastructure;
using Ledger.Api.Infrastructure.Idempotency;
using Ledger.Api.Infrastructure.Persistence;
using Ledger.Tests.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ledger.Tests.Idempotency;

/// <summary>E6.4: the gate against a real PostgreSQL, with real parallel connections.</summary>
[Collection(PostgresCollection.Name)]
public class IdempotencyGateTests(PostgresFixture pg)
{
    private sealed class Db(string connectionString, Guid account)
    {
        public string ConnectionString { get; } = connectionString;
        public Guid Account { get; } = account;
        public LedgerDbContext NewContext() => new(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(ConnectionString).Options);

        public async Task<long> CountAsync(string sql, params (string, object)[] parameters)
        {
            await using var c = new NpgsqlConnection(ConnectionString);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        public async Task ExecuteAsync(string sql, params (string, object)[] parameters)
        {
            await using var c = new NpgsqlConnection(ConnectionString);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task<Db> NewDbAsync()
    {
        var cs = await pg.NewDatabaseAsync();
        await LedgerDatabase.MigrateAsync(cs);
        var db = new Db(cs, Guid.NewGuid());
        await db.ExecuteAsync("INSERT INTO accounts (id, cash_micro, reserved_micro, version) VALUES (@id, 100000000000, 0, 0)", ("id", db.Account));
        return db;
    }

    /// <summary>Work that writes a real order row, as the order flow will, and answers 201 with its id.</summary>
    private static Func<LedgerDbContext, Task<WorkResult>> OrderWork(Guid account, Action? afterWrite = null, Func<Task>? hold = null) => async ctx =>
    {
        var id = Guid.NewGuid();
        await ctx.Database.ExecuteSqlAsync($"""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity)
            VALUES ({id}, {account}, 'BTCUSDT', 'buy', 'market', 'rejected', 100000000)
            """);
        afterWrite?.Invoke();
        if (hold is not null) await hold();
        return new WorkResult.Commit(201, $"{{\"orderId\":\"{id}\"}}", id);
    };

    private static async Task<GateOutcome> RunAsync(Db db, string key, string hash, Func<LedgerDbContext, Task<WorkResult>> work, Guid? account = null)
    {
        await using var ctx = db.NewContext();
        return await IdempotencyGate.RunAsync(ctx, account ?? db.Account, key, hash, work);
    }

    [Fact]
    public async Task The_first_request_runs_the_work_once_and_the_same_request_again_gets_the_stored_answer()
    {
        var db = await NewDbAsync();
        var runs = 0;
        Func<LedgerDbContext, Task<WorkResult>> work = async ctx =>
        {
            Interlocked.Increment(ref runs);
            return await OrderWork(db.Account)(ctx);
        };
        var first = await RunAsync(db, "key-number-1", "hash-a", work);
        Assert.Equal(GateKind.Fresh, first.Kind);
        Assert.Equal(201, first.Status);
        var again = await RunAsync(db, "key-number-1", "hash-a", work);
        Assert.Equal(GateKind.Replayed, again.Kind);
        Assert.Equal(201, again.Status);
        Assert.Equal(first.Body, again.Body); // the stored answer, byte for byte
        Assert.Equal(first.OrderId, again.OrderId);
        Assert.Equal(1, runs);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM idempotency_keys WHERE status = 'completed' AND order_id IS NOT NULL AND response_status = 201"));
    }

    [Fact]
    public async Task The_same_key_with_another_body_is_refused_and_nothing_changes()
    {
        var db = await NewDbAsync();
        var first = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        var ran = false;
        var other = await RunAsync(db, "key-number-1", "hash-b", ctx => { ran = true; return OrderWork(db.Account)(ctx); });
        Assert.Equal(GateKind.KeyReused, other.Kind);
        Assert.False(ran);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
        var replay = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(first.Body, replay.Body); // the stored answer is unchanged
    }

    [Fact]
    public async Task The_same_key_of_another_account_is_independent()
    {
        var db = await NewDbAsync();
        var other = Guid.NewGuid();
        await db.ExecuteAsync("INSERT INTO accounts (id, cash_micro, reserved_micro, version) VALUES (@id, 100000000000, 0, 0)", ("id", other));
        var a = await RunAsync(db, "shared-key-1", "hash-a", OrderWork(db.Account));
        var b = await RunAsync(db, "shared-key-1", "hash-a", OrderWork(other), other);
        Assert.Equal(GateKind.Fresh, a.Kind);
        Assert.Equal(GateKind.Fresh, b.Kind);
        Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
    }

    [Fact]
    public async Task While_the_first_request_is_inside_its_work_a_duplicate_gets_in_flight_at_once_and_after_the_commit_it_replays()
    {
        var db = await NewDbAsync();
        var inside = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var first = RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account, hold: async () =>
        {
            inside.SetResult();
            await release.Task;
        }));
        await inside.Task;
        var duplicate = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(GateKind.InFlight, duplicate.Kind);
        release.SetResult();
        var done = await first;
        Assert.Equal(GateKind.Fresh, done.Kind);
        var after = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(GateKind.Replayed, after.Kind);
        Assert.Equal(done.Body, after.Body);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
    }

    [Fact]
    public async Task Twenty_five_parallel_requests_with_one_key_run_the_work_exactly_once()
    {
        var db = await NewDbAsync();
        var runs = 0;
        Func<LedgerDbContext, Task<WorkResult>> work = async ctx =>
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(100); // long enough for the others to arrive while it is inside
            return await OrderWork(db.Account)(ctx);
        };
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => Task.Run(() => RunAsync(db, "key-number-1", "hash-a", work))));
        Assert.Equal(1, runs);
        Assert.Equal(1, outcomes.Count(o => o.Kind == GateKind.Fresh));
        Assert.All(outcomes.Where(o => o.Kind != GateKind.Fresh), o => Assert.True(o.Kind is GateKind.Replayed or GateKind.InFlight, o.Kind.ToString()));
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        var winner = outcomes.Single(o => o.Kind == GateKind.Fresh);
        Assert.All(outcomes.Where(o => o.Kind == GateKind.Replayed), o => Assert.Equal(winner.Body, o.Body));
        var later = await RunAsync(db, "key-number-1", "hash-a", work);
        Assert.Equal(GateKind.Replayed, later.Kind);
        Assert.Equal(winner.Body, later.Body);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_throwing_work_leaves_neither_the_order_nor_the_key_and_the_key_can_be_used_again()
    {
        var db = await NewDbAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account, afterWrite: () => throw new InvalidOperationException("boom"))));
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        var retry = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(GateKind.Fresh, retry.Kind);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM orders"));
    }

    [Fact]
    public async Task A_rejected_command_stores_nothing_and_the_same_key_works_after_the_cause_is_fixed()
    {
        var db = await NewDbAsync();
        var rejected = await RunAsync(db, "key-number-1", "hash-a", async ctx =>
        {
            await OrderWork(db.Account)(ctx); // wrote an order, then found it cannot be placed
            return new WorkResult.Reject(Results.Problem(type: "urn:pptrade:problem:insufficient-cash", title: "Not enough cash", statusCode: 422));
        });
        Assert.Equal(GateKind.Rejected, rejected.Kind);
        Assert.NotNull(rejected.Problem);
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        Assert.Equal(GateKind.Fresh, (await RunAsync(db, "key-number-1", "hash-b", OrderWork(db.Account))).Kind); // even with another body: nothing was stored
    }

    [Fact]
    public async Task A_connection_killed_in_the_middle_of_the_work_leaves_neither_the_order_nor_the_key()
    {
        var db = await NewDbAsync();
        var inside = new TaskCompletionSource<int>();
        var killed = new TaskCompletionSource();
        await using var ctx = db.NewContext();
        var running = IdempotencyGate.RunAsync(ctx, db.Account, "key-number-1", "hash-a", async c =>
        {
            await OrderWork(db.Account)(c);
            inside.SetResult(await c.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync());
            await killed.Task; // the work is in the middle of its transaction: its connection is killed from outside
            await c.Database.ExecuteSqlAsync($"SELECT 1"); // the next command finds the connection dead
            return new WorkResult.Commit(201, "{}", null);
        });
        var pid = await inside.Task;
        await db.ExecuteAsync("SELECT pg_terminate_backend(@pid)", ("pid", pid));
        killed.SetResult();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => running.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.IsNotType<TimeoutException>(failure); // it failed because of the dead connection, it did not hang
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM orders"));
        Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        Assert.Equal(GateKind.Fresh, (await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account))).Kind);
    }

    [Fact]
    public async Task A_key_older_than_24_hours_is_replaced_not_replayed()
    {
        var db = await NewDbAsync();
        var first = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        await db.ExecuteAsync("UPDATE idempotency_keys SET created_at = now() - interval '25 hours'");
        var again = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        Assert.Equal(GateKind.Fresh, again.Kind);
        Assert.NotEqual(first.Body, again.Body);
        Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM idempotency_keys"));
        // and an old key with another body is simply a new key too
        await db.ExecuteAsync("UPDATE idempotency_keys SET created_at = now() - interval '25 hours'");
        Assert.Equal(GateKind.Fresh, (await RunAsync(db, "key-number-1", "hash-b", OrderWork(db.Account))).Kind);
    }

    [Fact]
    public async Task The_non_fresh_outcomes_become_the_contracts_answers()
    {
        var db = await NewDbAsync();
        var fresh = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        var replay = await RunAsync(db, "key-number-1", "hash-a", OrderWork(db.Account));
        var reused = await RunAsync(db, "key-number-1", "hash-b", OrderWork(db.Account));

        async Task<(int Status, IHeaderDictionary Headers, string Body)> Run(IResult result)
        {
            var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
            http.Response.Body = new MemoryStream();
            await result.ExecuteAsync(http);
            http.Response.Body.Position = 0;
            return (http.Response.StatusCode, http.Response.Headers, await new StreamReader(http.Response.Body).ReadToEndAsync());
        }

        var replayed = await Run(IdempotencyAnswers.For(replay));
        Assert.Equal(201, replay.Status); // what is stored
        Assert.Equal(200, replayed.Status); // what the contract says a replay answers (the 201 was the first answer)
        Assert.Equal("true", replayed.Headers["Idempotent-Replayed"].ToString());
        Assert.Equal(fresh.Body, replayed.Body);

        var inFlight = await Run(IdempotencyAnswers.For(new GateOutcome(GateKind.InFlight)));
        Assert.Equal(409, inFlight.Status);
        Assert.Equal("1", inFlight.Headers["Retry-After"].ToString());
        Assert.Contains("urn:pptrade:problem:idempotency-in-flight", inFlight.Body);

        var reusedAnswer = await Run(IdempotencyAnswers.For(reused));
        Assert.Equal(422, reusedAnswer.Status);
        Assert.Contains("urn:pptrade:problem:idempotency-key-reused", reusedAnswer.Body);
    }
}
