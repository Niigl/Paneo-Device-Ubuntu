namespace Paneo.Device.Core;

/// <summary>Shown on the player page while the device waits for its approval.</summary>
public sealed record PendingApproval(string Fingerprint, string DeviceName);

/// <summary>Set while the Bluetooth setup is open: advertised name and the code for the app.</summary>
public sealed record SetupInfo(string Name, string Code);

/// <summary>What the agent tells the web page and the Bluetooth setup.</summary>
public sealed class AgentStatus
{
    volatile PendingApproval? _pending;
    volatile SetupInfo? _setup;
    volatile bool _connected;

    /// <summary>Set while the device is registering, null once it is approved.</summary>
    public PendingApproval? Pending
    {
        get => _pending;
        set => _pending = value;
    }

    public SetupInfo? Setup
    {
        get => _setup;
        set => _setup = value;
    }

    /// <summary>The worker accepted the device and the connection is up.</summary>
    public bool Connected
    {
        get => _connected;
        set => _connected = value;
    }
}
