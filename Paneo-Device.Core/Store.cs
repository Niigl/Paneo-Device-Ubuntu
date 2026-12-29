// Persistent device state on disk (survives restarts).
//
// Layout of the state directory:
// - device.key         private key (PEM, 0600)
// - device.csr         certificate signing request (PEM)
// - registration.json  request ID + poll secret while waiting for approval (0600)
// - device.json        device ID assigned by the master
// - device.crt         signed device certificate (PEM)
// - ca.crt             CA certificate of the master (PEM)

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Paneo.Device.Core;

public sealed record PendingRegistration(
    [property: JsonPropertyName("request_id")] string RequestId,
    [property: JsonPropertyName("poll_secret")] string PollSecret);

public sealed record DeviceInfo([property: JsonPropertyName("device_id")] string DeviceId);

public sealed record Credentials(string DeviceId, string CertPem, string CaPem);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PendingRegistration))]
[JsonSerializable(typeof(DeviceInfo))]
internal partial class StoreJsonContext : JsonSerializerContext;

public sealed class Store
{
    const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode SecretMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode PublicMode = SecretMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    readonly string _dir;

    Store(string dir) => _dir = dir;

    public static Store Open(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception e)
        {
            throw new IOException($"cannot create state dir {dir}: {e.Message}", e);
        }
        SetPermissions(dir, DirMode);
        return new Store(dir);
    }

    string PathOf(string name) => Path.Combine(_dir, name);

    // --- key / csr -------------------------------------------------------

    public string? ReadKey() => Read("device.key");
    public void WriteKey(string pem) => Write("device.key", pem, secret: true);
    public string? ReadCsr() => Read("device.csr");
    public void WriteCsr(string pem) => Write("device.csr", pem, secret: false);
    public void ClearCsr() => Remove("device.csr");

    // --- registration ----------------------------------------------------

    public PendingRegistration? ReadRegistration() =>
        ReadJson("registration.json", StoreJsonContext.Default.PendingRegistration);

    public void WriteRegistration(PendingRegistration reg) =>
        Write("registration.json", JsonSerializer.Serialize(reg, StoreJsonContext.Default.PendingRegistration), secret: true);

    public void ClearRegistration() => Remove("registration.json");

    // --- credentials -----------------------------------------------------

    public Credentials? ReadCredentials()
    {
        var info = ReadJson("device.json", StoreJsonContext.Default.DeviceInfo);
        var cert = Read("device.crt");
        var ca = Read("ca.crt");
        return info is not null && cert is not null && ca is not null
            ? new Credentials(info.DeviceId, cert, ca)
            : null;
    }

    public void WriteCredentials(Credentials creds)
    {
        Write("device.crt", creds.CertPem, secret: false);
        Write("ca.crt", creds.CaPem, secret: false);
        Write("device.json", JsonSerializer.Serialize(new DeviceInfo(creds.DeviceId), StoreJsonContext.Default.DeviceInfo), secret: false);
    }

    /// <summary>
    /// Removes device ID + certificates (e.g. after the certificate expired), so the device
    /// registers again. Key and CSR are kept.
    /// </summary>
    public void ClearCredentials()
    {
        Remove("device.crt");
        Remove("ca.crt");
        Remove("device.json");
    }

    // --- helpers ---------------------------------------------------------

    string? Read(string name)
    {
        try
        {
            return File.ReadAllText(PathOf(name));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception e)
        {
            throw new IOException($"cannot read {name}: {e.Message}", e);
        }
    }

    T? ReadJson<T>(string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        var text = Read(name);
        if (text is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize(text, type) ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new IOException($"{name} is corrupt: {e.Message}", e);
        }
    }

    /// <summary>Writes atomically (tmp file + rename).</summary>
    void Write(string name, string content, bool secret)
    {
        var target = PathOf(name);
        var tmp = PathOf(name + ".tmp");
        try
        {
            File.WriteAllText(tmp, content);
        }
        catch (Exception e)
        {
            throw new IOException($"cannot write {name}: {e.Message}", e);
        }
        SetPermissions(tmp, secret ? SecretMode : PublicMode);
        try
        {
            File.Move(tmp, target, overwrite: true);
        }
        catch (Exception e)
        {
            throw new IOException($"cannot replace {name}: {e.Message}", e);
        }
    }

    void Remove(string name)
    {
        try
        {
            File.Delete(PathOf(name)); // no error if missing
        }
        catch (Exception e)
        {
            throw new IOException($"cannot remove {name}: {e.Message}", e);
        }
    }

    static void SetPermissions(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception e)
        {
            throw new IOException($"cannot set permissions on {path}: {e.Message}", e);
        }
    }
}
