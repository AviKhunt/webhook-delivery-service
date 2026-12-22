using System.ComponentModel.DataAnnotations;
using Hookline.Core.Delivery;

namespace Hookline.Infrastructure.Delivery;

public sealed class DispatcherOptions : IValidatableObject
{
    public const string SectionName = "Dispatcher";

    /// <summary>The most requests one worker has open at a time.</summary>
    [Range(1, 1024)]
    public int Concurrency { get; init; } = 64;

    /// <summary>The most requests one worker has open to one endpoint, so a receiver that hangs cannot use every slot.</summary>
    [Range(1, 1024)]
    public int PerEndpointConcurrency { get; init; } = 8;

    /// <summary>The most requests one worker has open for one tenant, however many endpoints it registers.</summary>
    [Range(1, 1024)]
    public int PerTenantConcurrency { get; init; } = 16;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a claimed delivery stays hidden from other workers.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(60);

    [Range(1, 50)]
    public int MaxAttempts { get; init; } = 8;

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(5);

    [Range(1.0, 10.0)]
    public double Multiplier { get; init; } = 4;

    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromHours(6);

    [Range(1, 1000)]
    public int CircuitFailureThreshold { get; init; } = 10;

    public TimeSpan CircuitCooldown { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest a delivery may stay unfinished, whatever the state of its endpoint. After this it becomes a dead letter.
    /// </summary>
    public TimeSpan MaxDeliveryAge { get; init; } = TimeSpan.FromDays(3);

    /// <summary>Messages are deleted this long after their last delivery finished.</summary>
    [Range(1, 3650)]
    public int RetentionDays { get; init; } = 30;

    public RetryPolicy RetryPolicy => new(MaxAttempts, BaseDelay, Multiplier, MaxDelay);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        TimeSpan[] durations = [PollInterval, RequestTimeout, BaseDelay, MaxDelay, CircuitCooldown, MaxDeliveryAge];
        if (durations.Any(duration => duration <= TimeSpan.Zero))
        {
            yield return new ValidationResult("Dispatcher durations must be positive.");
        }

        // A lease shorter than the request would let a second worker send the same webhook mid-flight.
        if (LeaseDuration <= RequestTimeout)
        {
            yield return new ValidationResult(
                $"{nameof(LeaseDuration)} must be longer than {nameof(RequestTimeout)}.", [nameof(LeaseDuration)]);
        }
    }
}
