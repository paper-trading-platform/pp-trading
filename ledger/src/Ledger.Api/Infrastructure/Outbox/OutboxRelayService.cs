using Microsoft.Extensions.Logging;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>Runs the relay inside the service when `LEDGER_KAFKA_BOOTSTRAP_SERVERS` is set (E6.6); otherwise it does nothing and the service is as before.</summary>
public sealed class OutboxRelayService(IConfiguration configuration, ILogger<OutboxRelayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = RelaySettings.TryRead(configuration, out _);
        var connection = configuration["LEDGER_DB_CONNECTION"];
        if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(connection)) return;
        await Task.Yield(); // never delay the start of the host
        using var publisher = KafkaEventPublisher.Create(settings.BootstrapServers, logger);
        await new OutboxRelayLoop(connection, publisher, settings.Options, logger).RunAsync(stoppingToken);
    }
}
