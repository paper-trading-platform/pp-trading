using System.Text.Json;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>One outbox row as the relay sends it: the topic, the key (the account id), the payload text unchanged, and the event's own id.</summary>
public sealed record OutboxMessage(long Id, string Topic, string Key, string Payload, string? EventId)
{
    /// <summary>The event id is read from the payload's `eventId` so a consumer can de-duplicate without parsing the body; a payload without one has none.</summary>
    public static OutboxMessage From(long id, string topic, string key, string payload)
    {
        string? eventId = null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("eventId", out var e) && e.ValueKind == JsonValueKind.String) eventId = e.GetString();
        }
        catch (JsonException)
        {
            // the payload is jsonb, so this cannot happen; the message goes out without the header
        }
        return new OutboxMessage(id, topic, key, payload, eventId);
    }
}

/// <summary>
/// Sends ONE message and returns only when the broker has confirmed it (or throws when it has not). The relay sends rows one at a time, in id order,
/// so a refused row can never be overtaken by a later row of the same account.
/// </summary>
public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}
