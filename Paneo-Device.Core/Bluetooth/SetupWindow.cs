// When the device accepts a Bluetooth setup. Changing the worker or the network means control
// over a root shell, so a device that works normally does not accept it at all.

namespace Paneo.Device.Core.Bluetooth;

internal sealed class SetupWindow(DateTimeOffset started)
{
    /// <summary>A short connection loss (e.g. certificate renewal) does not open the window.</summary>
    public static readonly TimeSpan OfflineDelay = TimeSpan.FromSeconds(30);
    /// <summary>An approved device that is offline: only this long after a (re)start, i.e. with access to its power.</summary>
    public static readonly TimeSpan OfflineWindow = TimeSpan.FromMinutes(10);
    /// <summary>The app may finish (and see the result) after the device went online.</summary>
    public static readonly TimeSpan ActivityGrace = TimeSpan.FromMinutes(2);

    DateTimeOffset? _lastActivity;
    DateTimeOffset? _offlineSince = started;

    /// <summary>A message of an authenticated app.</summary>
    public void Activity(DateTimeOffset now) => _lastActivity = now;

    public bool IsOpen(DateTimeOffset now, bool configured, bool pending, bool connected)
    {
        if (connected)
            _offlineSince = null;
        else
            _offlineSince ??= now;

        // Not set up yet, or waiting for the approval.
        if (!configured || pending)
            return true;
        if (now - _lastActivity < ActivityGrace)
            return true;
        if (connected || now - _offlineSince < OfflineDelay)
            return false;
        var from = _lastActivity > started ? _lastActivity.Value : started;
        return now - from < OfflineWindow;
    }
}
