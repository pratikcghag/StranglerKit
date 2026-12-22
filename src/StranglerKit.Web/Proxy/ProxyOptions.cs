namespace StranglerKit.Web.Proxy;

/// <summary>Bound from the "Proxy" section. Without both URLs the app runs the simulated demo instead.</summary>
public sealed class ProxyOptions
{
    public Uri? LegacyUrl { get; set; }
    public Uri? ModernUrl { get; set; }

    /// <summary>Share of read requests answered by Modern when the app starts.</summary>
    public int CanaryPercent { get; set; }

    /// <summary>Parity below this rolls the canary back to 0%.</summary>
    public double MinParityPercent { get; set; } = 95;

    /// <summary>JSON fields that are expected to differ, such as timestamps and trace ids.</summary>
    public string[] IgnoredFields { get; set; } = [];

    /// <summary>Largest difference allowed between two numbers.</summary>
    public decimal NumericTolerance { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Responses larger than this still reach the caller but are not compared.</summary>
    public int MaxComparedBytes { get; set; } = 1024 * 1024;

    /// <summary>Comparisons waiting to run. When full, new ones are dropped so callers are never slowed down.</summary>
    public int ShadowQueueSize { get; set; } = 256;

    public bool IsConfigured => LegacyUrl is not null && ModernUrl is not null;
}
