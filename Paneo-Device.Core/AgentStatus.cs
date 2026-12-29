namespace Paneo.Device.Core;

/// <summary>Shown on the player page while the device waits for its approval.</summary>
public sealed record PendingApproval(string Fingerprint, string DeviceName);

/// <summary>What the agent tells the web page.</summary>
public sealed class AgentStatus
{
    volatile PendingApproval? _pending;

    /// <summary>Set while the device is registering, null once it is approved.</summary>
    public PendingApproval? Pending
    {
        get => _pending;
        set => _pending = value;
    }
}
