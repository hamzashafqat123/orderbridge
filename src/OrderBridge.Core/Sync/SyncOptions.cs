namespace OrderBridge.Core.Sync;

/// <summary>Message-level retry settings (the "Sync" config section).</summary>
public sealed class SyncOptions
{
    public const string Section = "Sync";

    /// <summary>Failed attempts before an order goes to the dead-letter table.</summary>
    public int MaxAttempts { get; set; } = 4;

    public double BaseDelaySeconds { get; set; } = 3;
    public double MaxDelaySeconds { get; set; } = 60;

    /// <summary>Number of concurrent queue consumers.</summary>
    public int Consumers { get; set; } = 2;

    public int OutboxPollMilliseconds { get; set; } = 500;
}

public static class Backoff
{
    /// <summary>
    /// Exponential backoff with +/-20% jitter: base * 2^(attempt-1), capped at the maximum.
    /// <paramref name="jitter"/> is a value in [0, 1).
    /// </summary>
    public static TimeSpan ForAttempt(int failedAttempts, SyncOptions options, double jitter)
    {
        var exponent = Math.Clamp(failedAttempts - 1, 0, 20);
        var seconds = Math.Min(options.MaxDelaySeconds, options.BaseDelaySeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds * (0.8 + 0.4 * jitter));
    }
}
