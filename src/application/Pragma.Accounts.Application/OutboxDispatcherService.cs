using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Application;

/// <summary>Settings of the outbox dispatcher (section "Outbox"). Validated at startup.</summary>
public sealed class OutboxOptions : IValidatableObject
{
    public const string Section = "Outbox";

    /// <summary>Runs the dispatcher inside this process. Disable it on replicas that must only serve HTTP.</summary>
    public bool DispatcherEnabled { get; set; } = true;

    /// <summary>Pause between polls of the outbox table.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "00:10:00")]
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Entries processed per cycle.</summary>
    [Range(1, 1000)]
    public int BatchSize { get; set; } = 50;

    /// <summary>Attempts before an entry is dead-lettered.</summary>
    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 8;

    /// <summary>First retry delay; doubles on every attempt.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "01:00:00")]
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound of the retry delay.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "1.00:00:00")]
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(15);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxDelay < BaseDelay)
        {
            yield return new ValidationResult("MaxDelay cannot be lower than BaseDelay", [nameof(MaxDelay)]);
        }
    }
}

/// <summary>
/// Background worker that drains the transactional outbox. Each cycle runs in its own scope; a failing
/// cycle is logged and retried on the next tick, so a broker outage never stops the host.
/// </summary>
internal sealed partial class OutboxDispatcherService(
    IServiceScopeFactory scopes,
    IOptions<OutboxOptions> options,
    TimeProvider clock,
    ILogger<OutboxDispatcherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PollInterval, clock);
        try
        {
            do
            {
                await DrainAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    /// <summary>Runs cycles back to back while the outbox keeps returning full batches.</summary>
    internal async Task DrainAsync(CancellationToken cancellationToken)
    {
        try
        {
            OutboxDispatchResult result;
            do
            {
                await using var scope = scopes.CreateAsyncScope();
                var useCase = scope.ServiceProvider.GetRequiredService<DispatchOutboxUseCase>();
                result = await useCase.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                if (result.Sent + result.Retried + result.DeadLettered > 0)
                {
                    LogCycle(logger, result.Sent, result.Retried, result.DeadLettered);
                }
            }
            while (result.Sent + result.Retried + result.DeadLettered >= options.Value.BatchSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCycleFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox cycle: {Sent} sent, {Retried} rescheduled, {DeadLettered} dead-lettered")]
    private static partial void LogCycle(ILogger logger, int sent, int retried, int deadLettered);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox cycle failed; it will be retried on the next tick")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}
