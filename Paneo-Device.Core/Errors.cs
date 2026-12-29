using Grpc.Core;

namespace Paneo.Device.Core;

internal static class Errors
{
    /// <summary>Message of the exception and all inner exceptions, "outer: inner: ...".</summary>
    public static string Describe(Exception e)
    {
        var parts = new List<string>();
        for (var current = e; current is not null; current = current.InnerException)
        {
            var msg = current switch
            {
                RpcException rpc => string.IsNullOrEmpty(rpc.Status.Detail)
                    ? rpc.StatusCode.ToString()
                    : $"{rpc.StatusCode}: {rpc.Status.Detail}",
                TaskCanceledException => "timed out",
                _ => current.Message,
            };
            if (!parts.Any(p => p.Contains(msg, StringComparison.Ordinal)))
                parts.Add(msg);
            if (current is RpcException { Status.DebugException: { } debug })
            {
                var inner = Describe(debug);
                if (!parts.Any(p => p.Contains(inner, StringComparison.Ordinal)))
                    parts.Add(inner);
            }
        }
        return string.Join(": ", parts);
    }
}
