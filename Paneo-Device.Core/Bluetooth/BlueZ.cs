// GATT server on BlueZ (org.bluez on the system D-Bus): one service with a write and a notify
// characteristic, plus the advertisement.

using Tmds.DBus;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(Tmds.DBus.Connection.DynamicAssemblyName)]

namespace Paneo.Device.Core.Bluetooth;

[DBusInterface("org.freedesktop.DBus.ObjectManager")]
internal interface IBlueZObjects : IDBusObject
{
    Task<IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>>> GetManagedObjectsAsync();
}

[DBusInterface("org.bluez.GattManager1")]
internal interface IGattManager1 : IDBusObject
{
    Task RegisterApplicationAsync(ObjectPath application, IDictionary<string, object> options);
}

[DBusInterface("org.bluez.LEAdvertisingManager1")]
internal interface ILEAdvertisingManager1 : IDBusObject
{
    Task RegisterAdvertisementAsync(ObjectPath advertisement, IDictionary<string, object> options);
    Task UnregisterAdvertisementAsync(ObjectPath advertisement);
}

[DBusInterface("org.bluez.Adapter1")]
internal interface IAdapter1 : IDBusObject
{
    Task SetAsync(string property, object value);
}

[DBusInterface("org.bluez.GattService1")]
internal interface IGattService1 : IDBusObject
{
    Task<object> GetAsync(string property);
    Task<IDictionary<string, object>> GetAllAsync();
    Task SetAsync(string property, object value);
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

[DBusInterface("org.bluez.GattCharacteristic1")]
internal interface IGattCharacteristic1 : IDBusObject
{
    Task WriteValueAsync(byte[] value, IDictionary<string, object> options);
    Task StartNotifyAsync();
    Task StopNotifyAsync();
    Task<object> GetAsync(string property);
    Task<IDictionary<string, object>> GetAllAsync();
    Task SetAsync(string property, object value);
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

[DBusInterface("org.bluez.LEAdvertisement1")]
internal interface ILEAdvertisement1 : IDBusObject
{
    Task ReleaseAsync();
    Task<object> GetAsync(string property);
    Task<IDictionary<string, object>> GetAllAsync();
    Task SetAsync(string property, object value);
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

internal static class GattPaths
{
    public static readonly ObjectPath Application = new("/de/paneo/device");
    public static readonly ObjectPath Service = new("/de/paneo/device/service0");
    public static readonly ObjectPath Rx = new("/de/paneo/device/service0/rx");
    public static readonly ObjectPath Tx = new("/de/paneo/device/service0/tx");
    public static readonly ObjectPath Advertisement = new("/de/paneo/device/advertisement0");
}

internal static class GattProperties
{
    public static IDictionary<string, object> Service => new Dictionary<string, object>
    {
        ["UUID"] = BleProtocol.ServiceUuid,
        ["Primary"] = true,
    };

    public static IDictionary<string, object> Characteristic(string uuid, params string[] flags) => new Dictionary<string, object>
    {
        ["UUID"] = uuid,
        ["Service"] = GattPaths.Service,
        ["Flags"] = flags,
    };
}

internal sealed class GattApplication : IBlueZObjects
{
    public ObjectPath ObjectPath => GattPaths.Application;

    public Task<IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>>> GetManagedObjectsAsync()
    {
        static IDictionary<string, IDictionary<string, object>> Of(string name, IDictionary<string, object> properties) =>
            new Dictionary<string, IDictionary<string, object>> { [name] = properties };

        IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>> objects =
            new Dictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>>
            {
                [GattPaths.Service] = Of("org.bluez.GattService1", GattProperties.Service),
                [GattPaths.Rx] = Of("org.bluez.GattCharacteristic1", GattProperties.Characteristic(BleProtocol.RxUuid, "write", "write-without-response")),
                [GattPaths.Tx] = Of("org.bluez.GattCharacteristic1", GattProperties.Characteristic(BleProtocol.TxUuid, "notify")),
            };
        return Task.FromResult(objects);
    }
}

/// <summary>Property access of the exported objects, their properties never change except for notifications.</summary>
internal abstract class GattObject(ObjectPath path)
{
    public ObjectPath ObjectPath => path;
    protected abstract IDictionary<string, object> Properties { get; }
    public Task<IDictionary<string, object>> GetAllAsync() => Task.FromResult(Properties);
    public Task<object> GetAsync(string property) => Task.FromResult(Properties[property]);
    public Task SetAsync(string property, object value) => Task.CompletedTask;
    public virtual Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler) =>
        Task.FromResult<IDisposable>(new Unsubscribe(() => { }));

    protected sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

internal sealed class GattService() : GattObject(GattPaths.Service), IGattService1
{
    protected override IDictionary<string, object> Properties => GattProperties.Service;
}

internal sealed class RxCharacteristic(Action<string, byte[], int> written) : GattObject(GattPaths.Rx), IGattCharacteristic1
{
    protected override IDictionary<string, object> Properties =>
        GattProperties.Characteristic(BleProtocol.RxUuid, "write", "write-without-response");

    public Task WriteValueAsync(byte[] value, IDictionary<string, object> options)
    {
        var device = options.TryGetValue("device", out var d) ? d.ToString() ?? "" : "";
        var mtu = options.TryGetValue("mtu", out var m) ? Convert.ToInt32(m) : 23;
        written(device, value, mtu);
        return Task.CompletedTask;
    }

    public Task StartNotifyAsync() => Task.CompletedTask;
    public Task StopNotifyAsync() => Task.CompletedTask;
}

internal sealed class TxCharacteristic(Action unsubscribed) : GattObject(GattPaths.Tx), IGattCharacteristic1
{
    event Action<PropertyChanges>? Changed;

    protected override IDictionary<string, object> Properties => GattProperties.Characteristic(BleProtocol.TxUuid, "notify");

    public override Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler)
    {
        Changed += handler;
        return Task.FromResult<IDisposable>(new Unsubscribe(() => Changed -= handler));
    }

    public void Notify(byte[] packet) =>
        Changed?.Invoke(new PropertyChanges([new KeyValuePair<string, object>("Value", packet)]));

    public Task WriteValueAsync(byte[] value, IDictionary<string, object> options) => Task.CompletedTask;
    public Task StartNotifyAsync() => Task.CompletedTask;

    public Task StopNotifyAsync()
    {
        unsubscribed();
        return Task.CompletedTask;
    }
}

internal sealed class Advertisement(string name) : GattObject(GattPaths.Advertisement), ILEAdvertisement1
{
    protected override IDictionary<string, object> Properties => new Dictionary<string, object>
    {
        ["Type"] = "peripheral",
        ["ServiceUUIDs"] = new[] { BleProtocol.ServiceUuid },
        ["LocalName"] = name,
        ["Discoverable"] = true,
    };

    public Task ReleaseAsync() => Task.CompletedTask;
}

/// <summary>Connection to BlueZ with the registered GATT service.</summary>
internal sealed class BlueZServer : IDisposable
{
    const string BlueZ = "org.bluez";
    readonly Connection _connection;
    readonly ILEAdvertisingManager1 _advertising;
    readonly TxCharacteristic _tx;
    public bool Advertising { get; private set; }

    BlueZServer(Connection connection, ILEAdvertisingManager1 advertising, TxCharacteristic tx)
    {
        _connection = connection;
        _advertising = advertising;
        _tx = tx;
    }

    public static async Task<BlueZServer> StartAsync(string name, Action<string, byte[], int> written, Action unsubscribed)
    {
        var connection = new Connection(Address.System ?? "unix:path=/run/dbus/system_bus_socket");
        try
        {
            await connection.ConnectAsync();
            var objects = await connection.CreateProxy<IBlueZObjects>(BlueZ, "/").GetManagedObjectsAsync();
            var adapter = objects
                .Where(o => o.Value.ContainsKey("org.bluez.GattManager1") && o.Value.ContainsKey("org.bluez.LEAdvertisingManager1"))
                .Select(o => (ObjectPath?)o.Key)
                .FirstOrDefault()
                ?? throw new InvalidOperationException("no Bluetooth LE adapter found");

            await connection.CreateProxy<IAdapter1>(BlueZ, adapter).SetAsync("Powered", true);

            var tx = new TxCharacteristic(unsubscribed);
            await connection.RegisterObjectsAsync(
                [new GattApplication(), new GattService(), new RxCharacteristic(written), tx, new Advertisement(name)]);
            await connection.CreateProxy<IGattManager1>(BlueZ, adapter)
                .RegisterApplicationAsync(GattPaths.Application, new Dictionary<string, object>());
            return new BlueZServer(connection, connection.CreateProxy<ILEAdvertisingManager1>(BlueZ, adapter), tx);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Also checks that BlueZ is still there (it forgets the service when restarted).</summary>
    public async Task CheckAsync(string expectedOwner)
    {
        if (await _connection.ResolveServiceOwnerAsync(BlueZ) != expectedOwner)
            throw new IOException("BlueZ was restarted");
    }

    public Task<string?> OwnerAsync() => _connection.ResolveServiceOwnerAsync(BlueZ);

    public async Task AdvertiseAsync(bool on)
    {
        if (on == Advertising)
            return;
        if (on)
            await _advertising.RegisterAdvertisementAsync(GattPaths.Advertisement, new Dictionary<string, object>());
        else
            await _advertising.UnregisterAdvertisementAsync(GattPaths.Advertisement);
        Advertising = on;
    }

    public void Notify(byte[] packet) => _tx.Notify(packet);

    public void Dispose() => _connection.Dispose();
}
