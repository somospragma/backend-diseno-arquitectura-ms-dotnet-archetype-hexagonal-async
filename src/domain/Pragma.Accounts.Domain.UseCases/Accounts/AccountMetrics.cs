using System.Diagnostics.Metrics;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>
/// Business metrics (System.Diagnostics.Metrics, part of the BCL). The composition root subscribes the
/// meter to OpenTelemetry with AddMeter(<see cref="MeterName"/>).
/// </summary>
public static class AccountMetrics
{
    public const string MeterName = "Pragma.Accounts";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    public static Counter<long> Created { get; } = Meter.CreateCounter<long>("accounts.created", "{account}", "Accounts opened");

    public static Counter<long> Updated { get; } = Meter.CreateCounter<long>("accounts.updated", "{account}", "Accounts updated (PUT or PATCH)");

    public static Counter<long> Deleted { get; } = Meter.CreateCounter<long>("accounts.deleted", "{account}", "Accounts soft deleted");

    public static Counter<long> OutboxSent { get; } = Meter.CreateCounter<long>("outbox.sent", "{event}", "Outbox events delivered to the broker");

    public static Counter<long> OutboxRetried { get; } = Meter.CreateCounter<long>("outbox.retried", "{event}", "Outbox delivery attempts that failed and were rescheduled");

    public static Counter<long> OutboxDeadLettered { get; } = Meter.CreateCounter<long>("outbox.dead_lettered", "{event}", "Outbox events that exhausted their attempts");

    public static Counter<long> EventsHandled { get; } = Meter.CreateCounter<long>("accounts.events_handled", "{event}", "Account events received from the broker and projected");
    public static Counter<long> IdempotentReplays { get; } = Meter.CreateCounter<long>("idempotency.replays", "{request}", "Requests answered from a stored Idempotency-Key response");
}
