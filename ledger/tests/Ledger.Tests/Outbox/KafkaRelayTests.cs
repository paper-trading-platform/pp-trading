using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;
using Testcontainers.Kafka;

namespace Ledger.Tests.Outbox;

/// <summary>One real Kafka (the compose image) with the `order-events` topic as contracts/events/topics.yaml defines it (3 partitions).</summary>
public sealed class KafkaFixture : IAsyncLifetime
{
    private KafkaContainer _container = null!;
    public string Bootstrap { get; private set; } = "";
    public string ContainerId => _container.Id;

    public async Task InitializeAsync()
    {
        _container = new KafkaBuilder("apache/kafka:3.9.0").Build();
        await _container.StartAsync();
        Bootstrap = _container.GetBootstrapAddress();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = "order-events", NumPartitions = 3, ReplicationFactor = 1 }]);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition(Name)]
public sealed class KafkaCollection : ICollectionFixture<PostgresFixture>, ICollectionFixture<ValkeyFixture>, ICollectionFixture<KafkaFixture>
{
    public const string Name = "kafka";
}

/// <summary>E6.6 check 7: real orders through POST /orders, the real relay inside the service, a real broker and a real consumer.</summary>
[Collection(KafkaCollection.Name)]
public class KafkaRelayTests(PostgresFixture pg, ValkeyFixture valkey, KafkaFixture kafka)
{
    private sealed record Received(string Key, string Value, string? EventId, int Partition);

    private List<Received> Consume(int atLeast, TimeSpan within)
    {
        var config = new ConsumerConfig { BootstrapServers = kafka.Bootstrap, GroupId = "test-" + Guid.NewGuid().ToString("N"), AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false };
        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe("order-events");
        var seen = new List<Received>();
        var end = DateTime.UtcNow + within;
        while (seen.Count < atLeast && DateTime.UtcNow < end)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result is null) continue;
            var header = result.Message.Headers.TryGetLastBytes("event-id", out var bytes) ? Encoding.UTF8.GetString(bytes) : null;
            seen.Add(new Received(result.Message.Key, result.Message.Value, header, result.Partition.Value));
        }
        return seen;
    }

    private async Task<OrderEnv> StartAsync()
    {
        var env = await OrderEnv.CreateAsync(pg, valkey, kafka: kafka.Bootstrap);
        await env.SetPriceAsync("100.00000000");
        return env;
    }

    [Fact]
    public async Task Real_orders_arrive_on_the_topic_keyed_by_account_valid_and_in_order_per_account()
    {
        await using var env = await StartAsync();
        var users = new[] { env.Alice, env.Bob, Guid.NewGuid() };
        var tasks = users.SelectMany(u => Enumerable.Range(0, 8).Select(_ => env.BuyAsync(u, "0.10000000"))).ToArray();
        Assert.All(await Task.WhenAll(tasks), r => Assert.Equal(201, r.Status));

        var got = Consume(24, TimeSpan.FromSeconds(90));
        Assert.True(got.Count >= 24, $"only {got.Count} messages arrived");
        var distinct = got.GroupBy(g => JsonNode.Parse(g.Value)!["eventId"]!.GetValue<string>()).Select(g => g.First()).ToList();
        Assert.Equal(24, distinct.Count);
        foreach (var message in distinct)
        {
            var json = JsonNode.Parse(message.Value)!;
            Assert.True(OrderEnv.Valid(OrderEnv.EventSchema, json), message.Value);
            Assert.Equal(json["payload"]!["accountId"]!.GetValue<string>(), message.Key);
            Assert.Equal(json["eventId"]!.GetValue<string>(), message.EventId);
        }
        foreach (var account in distinct.GroupBy(d => d.Key))
        {
            Assert.Single(account.Select(a => a.Partition).Distinct()); // the key decides the partition
            var sequences = account.Select(a => JsonNode.Parse(a.Value)!["payload"]!["sequence"]!.GetValue<long>()).ToArray();
            Assert.Equal(sequences.OrderBy(s => s), sequences); // per account the sequence rises
        }
        await env.Ledger.WaitForAsync(async () => await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NULL") == 0);
        string logs;
        lock (env.Ledger.Logs.Lines) logs = string.Join("|", env.Ledger.Logs.Lines);
        Assert.DoesNotContain(kafka.Bootstrap, logs); // no broker address, and no payload, in a log line
        Assert.DoesNotContain("accountId", logs);
    }

    [Fact]
    public async Task A_broker_that_stops_answering_delays_the_events_but_orders_keep_working_and_nothing_is_lost()
    {
        await using var env = await StartAsync();
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.10000000")).Status);
        await env.Ledger.WaitForAsync(async () => await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NULL") == 0);

        Docker("pause");
        try
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 5; i++) Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.10000000")).Status); // the ledger does not wait for Kafka
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
            await Task.Delay(3000);
            Assert.True(await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NULL") >= 1); // they wait in the table
        }
        finally
        {
            Docker("unpause");
        }
        await env.Ledger.WaitForAsync(async () => await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NULL") == 0, 120);
        var got = Consume(6, TimeSpan.FromSeconds(60));
        var ids = got.Select(g => JsonNode.Parse(g.Value)!["eventId"]!.GetValue<string>()).Distinct().Count();
        Assert.Equal(6, ids); // all six events of the account reached the topic, at least once
        var sequences = got.Where(g => g.Key == env.Alice.ToString("D")).Select(g => JsonNode.Parse(g.Value)!["payload"]!["sequence"]!.GetValue<long>()).ToArray();
        Assert.Equal(sequences.OrderBy(s => s), sequences);
    }

    private void Docker(string verb)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", $"{verb} {kafka.ContainerId}") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit(30000);
        Assert.Equal(0, process.ExitCode);
    }
}
