using Ledger.Api.Infrastructure.Outbox;
using Ledger.Tests.Persistence;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Ledger.Tests.Outbox;

/// <summary>E6.6: the relay's rules against a real PostgreSQL, with a publisher the test controls.</summary>
[Collection(PostgresCollection.Name)]
public class RelayTests(PostgresFixture pg)
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [Fact]
    public async Task Every_unpublished_row_is_published_lowest_id_first_and_then_marked()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        foreach (var id in new long[] { 5, 2, 9, 3 }) await env.InsertAsync(id, id % 2 == 0 ? A : B); // inserted in no particular order
        var publisher = new FakePublisher();
        var round = await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.Equal(new long[] { 2, 3, 5, 9 }, publisher.Ids);
        Assert.Equal(4, round.Published);
        Assert.False(round.Failed);
        Assert.Equal(0, await env.UnpublishedAsync());
        Assert.Equal(4, await env.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NOT NULL"));
        Assert.Equal(0, (await env.Relay(publisher).RunOnceAsync(CancellationToken.None)).Published); // nothing twice
    }

    [Fact]
    public async Task The_message_carries_the_topic_the_key_the_payload_unchanged_and_the_event_id()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A);
        var publisher = new FakePublisher();
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        var message = Assert.Single(publisher.Published);
        Assert.Equal("order-events", message.Topic);
        Assert.Equal(A.ToString("D"), message.Key);
        var stored = await env.ScalarAsync<string>("SELECT payload::text FROM outbox WHERE id = 1");
        Assert.Equal(System.Text.Json.JsonDocument.Parse(stored).RootElement.GetProperty("eventId").GetString(), message.EventId);
        Assert.Equal(System.Text.Json.JsonDocument.Parse(stored).RootElement.GetRawText(), System.Text.Json.JsonDocument.Parse(message.Payload).RootElement.GetRawText());
    }

    [Fact]
    public async Task A_row_that_commits_after_a_higher_id_was_published_is_still_published()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await using var slow = new NpgsqlConnection(env.ConnectionString);
        await slow.OpenAsync();
        await using var tx = await slow.BeginTransactionAsync();
        await env.InsertAsync(1, A, on: slow); // taken first, committed last
        await env.InsertAsync(2, B);           // taken second, committed first
        var publisher = new FakePublisher();
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.Equal(new long[] { 2 }, publisher.Ids);
        await tx.CommitAsync();
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.Equal(new long[] { 2, 1 }, publisher.Ids); // a cursor "id > 2" would have skipped it for ever
        Assert.Equal(0, await env.UnpublishedAsync());
    }

    [Fact]
    public async Task Each_accounts_rows_reach_the_publisher_in_ascending_id_even_when_other_accounts_commit_late()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await using var slow = new NpgsqlConnection(env.ConnectionString);
        await slow.OpenAsync();
        await using var tx = await slow.BeginTransactionAsync();
        await env.InsertAsync(10, B, on: slow);
        await env.InsertAsync(11, A);
        await env.InsertAsync(12, A);
        var publisher = new FakePublisher();
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        await tx.CommitAsync();
        await env.InsertAsync(13, B);
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        foreach (var account in new[] { A, B })
        {
            var ids = publisher.Published.Where(m => m.Key == account.ToString("D")).Select(m => m.Id).ToArray();
            Assert.Equal(ids.OrderBy(i => i), ids);
        }
        Assert.Equal(4, publisher.Ids.Length);
    }

    [Fact]
    public async Task A_failing_row_stops_the_batch_there_the_rows_before_are_marked_and_the_rest_wait()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        for (long id = 1; id <= 6; id++) await env.InsertAsync(id, id % 2 == 0 ? A : B);
        var publisher = new FakePublisher { FailIds = { 4 } };
        var round = await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.True(round.Failed);
        Assert.Equal(new long[] { 1, 2, 3 }, publisher.Ids); // 5 and 6 were not even tried: skipping 4 would reorder account A
        Assert.Equal(3, round.Published);
        Assert.Equal(new long[] { 4, 5, 6 }, await UnpublishedIdsAsync(env));
        publisher.FailIds.Clear();
        var next = await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6 }, publisher.Ids); // the next round starts at the failed row
        Assert.Equal(3, next.Published);
        Assert.Equal(0, await env.UnpublishedAsync());
    }

    [Fact]
    public async Task A_publisher_that_throws_on_the_first_row_marks_nothing()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A);
        await env.InsertAsync(2, A);
        var publisher = new FakePublisher { FailIds = { 1 } };
        var round = await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.True(round.Failed);
        Assert.Equal(0, round.Published);
        Assert.Equal(2, await env.UnpublishedAsync());
    }

    [Fact]
    public async Task A_row_is_not_marked_before_the_publisher_confirmed_it()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A);
        var seenUnmarkedWhileSending = false;
        var publisher = new FakePublisher
        {
            Before = async _ => seenUnmarkedWhileSending = await env.UnpublishedAsync() == 1,
        };
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.True(seenUnmarkedWhileSending);
        Assert.Equal(0, await env.UnpublishedAsync());
    }

    [Fact]
    public async Task A_crash_between_the_delivery_and_the_mark_publishes_the_rows_again_and_loses_none()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        for (long id = 1; id <= 3; id++) await env.InsertAsync(id, A);
        // the mark fails (the process "dies" after the broker confirmed): refuse every update of the outbox
        await env.ExecuteAsync("""
            CREATE FUNCTION no_mark() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'mark refused'; END $$ LANGUAGE plpgsql;
            CREATE TRIGGER no_mark BEFORE UPDATE ON outbox FOR EACH ROW EXECUTE FUNCTION no_mark();
            """);
        var publisher = new FakePublisher();
        await Assert.ThrowsAnyAsync<Exception>(() => env.Relay(publisher).RunOnceAsync(CancellationToken.None));
        Assert.Equal(new long[] { 1, 2, 3 }, publisher.Ids);
        Assert.Equal(3, await env.UnpublishedAsync()); // nothing is lost: all three still wait
        await env.ExecuteAsync("DROP TRIGGER no_mark ON outbox; DROP FUNCTION no_mark();");
        await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.Equal(new long[] { 1, 2, 3, 1, 2, 3 }, publisher.Ids); // duplicates, in order
        Assert.Equal(0, await env.UnpublishedAsync());
    }

    [Fact]
    public async Task A_row_that_fails_every_time_blocks_everything_behind_it_until_it_can_be_published()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        for (long id = 1; id <= 4; id++) await env.InsertAsync(id, id == 2 ? B : A);
        var publisher = new FakePublisher { FailIds = { 2 } };
        using var stop = new CancellationTokenSource();
        var loop = env.Loop(publisher);
        var run = Task.Run(() => loop.RunAsync(stop.Token));
        await env.WaitAsync(async () => publisher.Attempts >= 6); // it keeps retrying the same row
        Assert.Equal(new long[] { 1 }, publisher.Ids.Distinct().ToArray()); // nothing after row 2 was published, of any account
        Assert.Equal(3, await env.UnpublishedAsync());
        publisher.FailIds.Clear();
        await env.WaitAsync(async () => await env.UnpublishedAsync() == 0);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, publisher.Ids.Distinct().OrderBy(i => i).ToArray());
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Only_one_relay_publishes_at_a_time_and_the_standby_takes_over_when_the_first_stops()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A);
        var gate = new TaskCompletionSource();
        var inside = new TaskCompletionSource();
        var first = new FakePublisher { Before = async _ => { inside.TrySetResult(); await gate.Task; } };
        var second = new FakePublisher();
        using var stopFirst = new CancellationTokenSource();
        using var stopSecond = new CancellationTokenSource();
        var runFirst = Task.Run(() => env.Loop(first).RunAsync(stopFirst.Token));
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(15)); // the first relay is in the middle of row 1
        var runSecond = Task.Run(() => env.Loop(second).RunAsync(stopSecond.Token));
        await env.InsertAsync(2, A);
        await Task.Delay(500); // the second one is awake and looking, but must not publish while the first is active
        Assert.Empty(second.Ids);
        Assert.Equal(0, second.Attempts);
        gate.SetResult();
        await env.WaitAsync(async () => await env.UnpublishedAsync() == 0);
        Assert.Empty(second.Ids); // the first one published both rows
        stopFirst.Cancel();
        await runFirst.WaitAsync(TimeSpan.FromSeconds(10));
        await env.InsertAsync(3, A);
        await env.WaitAsync(async () => second.Ids.Length == 1); // the standby took over
        Assert.Equal(new long[] { 3 }, second.Ids);
        stopSecond.Cancel();
        await runSecond.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_row_for_another_topic_is_never_published_and_halts_the_relay_after_the_rows_before_it()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A);
        await env.InsertAsync(2, A, topic: "something-else");
        await env.InsertAsync(3, A);
        var publisher = new FakePublisher();
        var round = await env.Relay(publisher).RunOnceAsync(CancellationToken.None);
        Assert.True(round.Halted);
        Assert.Equal(new long[] { 1 }, publisher.Ids);
        Assert.Equal(new long[] { 2, 3 }, await UnpublishedIdsAsync(env));

        // in the loop the relay stays halted: it does not retry, it does not publish row 3
        using var stop = new CancellationTokenSource();
        var loop = env.Loop(publisher);
        var run = Task.Run(() => loop.RunAsync(stop.Token));
        await env.WaitAsync(async () => loop.Halted);
        await Task.Delay(200);
        Assert.Equal(new long[] { 1 }, publisher.Ids);
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Logs_carry_counts_and_error_types_but_never_a_payload_a_key_or_a_message()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        await env.InsertAsync(1, A, marker: "SECRETSYMBOL");
        var publisher = new FakePublisher { FailIds = { 1 } };
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => env.Loop(publisher).RunAsync(stop.Token));
        await env.WaitAsync(async () => publisher.Attempts >= 3);
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        string all;
        lock (env.Logs.Lines) all = string.Join("\n", env.Logs.Lines);
        Assert.NotEmpty(all);
        Assert.DoesNotContain("SECRETSYMBOL", all);
        Assert.DoesNotContain(A.ToString("D"), all);
        Assert.DoesNotContain("refused the message", all); // an exception's text can hold addresses: only its type is logged
        Assert.Contains("InvalidOperationException", all);
    }

    [Fact]
    public async Task Cancelling_in_the_middle_marks_what_was_confirmed_and_nothing_else()
    {
        await using var env = await RelayEnv.CreateAsync(pg);
        for (long id = 1; id <= 4; id++) await env.InsertAsync(id, A);
        using var stop = new CancellationTokenSource();
        var publisher = new FakePublisher { Before = m => { if (m.Id == 3) stop.Cancel(); return Task.CompletedTask; } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Relay(publisher).RunOnceAsync(stop.Token));
        // rows 1 and 2 were confirmed and are marked; row 3 was confirmed by the fake only after the cancel and is left to be sent again
        var left = await UnpublishedIdsAsync(env);
        Assert.True(left.SequenceEqual(new long[] { 3, 4 }) || left.SequenceEqual(new long[] { 4 }), string.Join(",", left));
    }

    private static async Task<long[]> UnpublishedIdsAsync(RelayEnv env)
    {
        await using var c = new NpgsqlConnection(env.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT id FROM outbox WHERE published_at IS NULL ORDER BY id", c);
        await using var r = await cmd.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await r.ReadAsync()) ids.Add(r.GetInt64(0));
        return [.. ids];
    }

    // ------------------------------------------------------------------ settings and the producer's configuration

    private static IConfiguration Config(params (string, string?)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

    [Fact]
    public void Without_bootstrap_servers_the_relay_is_off()
    {
        var settings = RelaySettings.TryRead(Config(), out var bad);
        Assert.Null(bad);
        Assert.NotNull(settings);
        Assert.False(settings!.Enabled);
        Assert.False(RelaySettings.TryRead(Config(("LEDGER_KAFKA_BOOTSTRAP_SERVERS", "kafka:9092"), ("LEDGER_RELAY_ENABLED", "false")), out _)!.Enabled);
    }

    [Fact]
    public void With_bootstrap_servers_the_relay_is_on_with_the_defaults()
    {
        var settings = RelaySettings.TryRead(Config(("LEDGER_KAFKA_BOOTSTRAP_SERVERS", "kafka:9092")), out _)!;
        Assert.True(settings.Enabled);
        Assert.Equal("kafka:9092", settings.BootstrapServers);
        Assert.Equal(100, settings.Options.Batch);
        Assert.Equal(TimeSpan.FromMilliseconds(200), settings.Options.Poll);
    }

    [Theory]
    [InlineData("LEDGER_RELAY_BATCH", "0")]
    [InlineData("LEDGER_RELAY_BATCH", "1001")]
    [InlineData("LEDGER_RELAY_BATCH", "abc")]
    [InlineData("LEDGER_RELAY_BATCH", "-5")]
    [InlineData("LEDGER_RELAY_POLL_MS", "0")]
    [InlineData("LEDGER_RELAY_POLL_MS", "9")]
    [InlineData("LEDGER_RELAY_POLL_MS", "60001")]
    [InlineData("LEDGER_RELAY_POLL_MS", "1.5")]
    [InlineData("LEDGER_RELAY_ENABLED", "maybe")]
    public void A_bad_relay_setting_is_refused_by_name_only(string name, string value)
    {
        var settings = RelaySettings.TryRead(Config(("LEDGER_KAFKA_BOOTSTRAP_SERVERS", "kafka:9092"), (name, value)), out var bad);
        Assert.Null(settings);
        Assert.Equal(name, bad);
    }

    [Fact]
    public void The_producer_is_idempotent_and_waits_for_every_replica()
    {
        var config = KafkaEventPublisher.BuildConfig("kafka:9092");
        Assert.True(config.EnableIdempotence);
        Assert.Equal(Confluent.Kafka.Acks.All, config.Acks);
        Assert.Equal("kafka:9092", config.BootstrapServers);
        Assert.True(config.MessageTimeoutMs is > 0 and <= 30000); // a failure comes back as a failure, never as a hang
    }
}
