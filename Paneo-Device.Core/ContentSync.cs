// Keeps the local plan and files up to date over the open mTLS connection.

using Grpc.Core;
using Microsoft.Extensions.Logging;
using Paneo.Content.V1;
using Paneo.Device.V1;

namespace Paneo.Device.Core;

internal sealed class ContentSync(DeviceService.DeviceServiceClient client, string deviceId, ContentStore store, ILogger log)
{
    static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The master does not know this device (any more): it must not keep showing its content.</summary>
    public static bool IsDeviceRefused(RpcException e) =>
        e.StatusCode == StatusCode.PermissionDenied
        && e.Status.Detail is "Device is Revoked" or "Device is Rejected" or "Unknown certificate";

    /// <summary>Checks for changes every <paramref name="interval"/> until cancelled.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(ct);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented)
            {
                log.LogWarning("the worker does not support schedules yet, update the worker");
                return;
            }
            catch (RpcException e) when (IsDeviceRefused(e))
            {
                log.LogWarning("device refused ({Detail}), removing scheduled content", e.Status.Detail);
                store.Clear();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("content sync failed: {Error}; retrying in {Seconds}s", Errors.Describe(e), (int)interval.TotalSeconds);
            }

            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task SyncAsync(CancellationToken ct)
    {
        var current = store.Plan;
        var plan = await client.GetScheduleAsync(new GetScheduleRequest
        {
            DeviceId = deviceId,
            // Ask for the full plan if a local file got lost.
            KnownRevision = current.Files.All(store.Has) ? current.Revision : "",
        }, deadline: DateTime.UtcNow + CallTimeout, cancellationToken: ct);

        if (plan.Unchanged)
            return;

        // The old plan stays active until every file of the new one is here.
        Directory.CreateDirectory(store.Folder);
        foreach (var file in plan.Files.Where(f => !store.Has(f)))
            await DownloadAsync(file, ct);

        store.Activate(plan);
        log.LogInformation("schedule updated: {Schedules} schedule(s), {Files} file(s)", plan.Schedules.Count, plan.Files.Count);
    }

    async Task DownloadAsync(ContentFile file, CancellationToken ct)
    {
        log.LogInformation("downloading {File} ({Size} bytes)", file.Key, file.Size);
        using var call = client.DownloadFile(new DownloadFileRequest { DeviceId = deviceId, FileKey = file.Key },
            deadline: DateTime.UtcNow + DownloadTimeout, cancellationToken: ct);

        var target = store.PathOf(file);
        var temp = target + ".part";
        try
        {
            await using (var stream = File.Create(temp))
            {
                var first = true;
                while (await call.ResponseStream.MoveNext(ct))
                {
                    var chunk = call.ResponseStream.Current;
                    if (first && chunk.Version != file.Version)
                        throw new IOException($"{file.Key} changed during the sync");
                    first = false;
                    await stream.WriteAsync(chunk.Data.Memory, ct);
                }
                if (stream.Length != file.Size)
                    throw new IOException($"{file.Key} is incomplete ({stream.Length} of {file.Size} bytes)");
            }
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
