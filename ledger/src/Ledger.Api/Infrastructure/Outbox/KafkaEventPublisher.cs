using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>
/// The Kafka side of the relay (E6.6). `acks=all` and an idempotent producer (retries cannot duplicate or reorder inside one producer session), a
/// message timeout so that a broker that does not answer is a failure and not a hang. One message at a time: the call returns after the broker's
/// delivery report, and anything but "persisted" is an exception.
/// </summary>
public sealed class KafkaEventPublisher(IProducer<string, string> producer) : IEventPublisher, IDisposable
{
    public static ProducerConfig BuildConfig(string bootstrapServers) => new()
    {
        BootstrapServers = bootstrapServers,
        Acks = Acks.All,
        EnableIdempotence = true,
        MessageTimeoutMs = 10_000,
        SocketTimeoutMs = 10_000,
        LingerMs = 0,
        AllowAutoCreateTopics = false, // the kafka-init job creates the topic with its 3 partitions
        ClientId = "ledger-outbox-relay",
    };

    /// <summary>
    /// librdkafka writes its own log lines to stderr, and they hold broker addresses. They are taken over here: only the severity and the facility
    /// (and, for an error, its code) reach our logger, never the text.
    /// </summary>
    public static KafkaEventPublisher Create(string bootstrapServers, ILogger logger) => new(new ProducerBuilder<string, string>(BuildConfig(bootstrapServers))
        .SetLogHandler((_, message) => logger.Log(message.Level <= SyslogLevel.Error ? LogLevel.Error : message.Level <= SyslogLevel.Warning ? LogLevel.Warning : LogLevel.Debug, "kafka client {Facility}", message.Facility))
        .SetErrorHandler((_, error) => logger.LogWarning("kafka client error {Code}", error.Code))
        .Build());

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        var kafkaMessage = new Message<string, string> { Key = message.Key, Value = message.Payload };
        if (message.EventId is not null) kafkaMessage.Headers = [new Header("event-id", Encoding.UTF8.GetBytes(message.EventId))];
        var result = await producer.ProduceAsync(message.Topic, kafkaMessage, ct);
        if (result.Status != PersistenceStatus.Persisted) throw new KafkaNotPersistedException();
    }

    public void Dispose()
    {
        producer.Flush(TimeSpan.FromSeconds(5));
        producer.Dispose();
    }
}

/// <summary>The broker did not confirm that the message was written. No address or payload in the message.</summary>
public sealed class KafkaNotPersistedException() : Exception("the broker did not confirm the message");
