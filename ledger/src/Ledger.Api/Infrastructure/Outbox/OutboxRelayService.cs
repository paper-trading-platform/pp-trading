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
        var wait = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try // nothing here may stop the host: the ledger works without the relay
            {
                using var publisher = KafkaEventPublisher.Create(settings.BootstrapServers, logger);
                await new OutboxRelayLoop(connection, publisher, settings.Options, logger).RunAsync(stoppingToken);
                return;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("outbox relay stopped ({ErrorType}); starting again", e.GetType().Name);
                try { await Task.Delay(wait, stoppingToken); } catch (OperationCanceledException) { return; }
                wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 30));
            }
            catch (Exception) { return; } // shutting down; a failing Flush must not surface
        }
    }
}
