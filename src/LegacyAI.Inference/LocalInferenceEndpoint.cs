using System.Net;
using System.Net.Sockets;

namespace LegacyAI.Inference;

public static class LocalInferenceEndpoint
{
    public static bool IsLocal(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            return false;
        var host = endpoint.IdnHost;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)) ||
               (RunningInContainer && host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase));
    }

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            IPAddress address;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) address = IPAddress.Loopback;
            else if (IPAddress.TryParse(host.Trim('[', ']'), out var numeric) && IPAddress.IsLoopback(numeric))
                address = numeric;
            else if (RunningInContainer && host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase))
            {
                var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                address = addresses.FirstOrDefault(IsPrivateAddress) ??
                    throw new HttpRequestException("Docker host name did not resolve to a local/private address.");
            }
            else throw new HttpRequestException("Only local inference connections are permitted.");
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };

    private static bool RunningInContainer =>
        Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
            : (bytes[0] & 0xfe) == 0xfc;
    }
}
