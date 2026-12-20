using System.Net;
using System.Net.Sockets;

namespace Demotrack.Ingestion;

internal sealed partial class EmployerAffiliationConnector
{
    private static HttpClient CreatePublicClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(7),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0,
        ConnectCallback = ConnectPublicAsync
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
        if (context.DnsEndPoint.Port != 443 || addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new NonPublicAddressException();

        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // Connect to the checked address, leaving the declared DNS name for HTTPS certificate validation.
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException error)
            {
                socket.Dispose();
                lastError = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Connexion au site de l’employeur impossible.", lastError);
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                0 or 10 or 127 or >= 224 => false,
                100 when bytes[1] is >= 64 and <= 127 => false,
                168 when bytes[1..] is [63, 129, 16] => false,
                169 when bytes[1] == 254 => false,
                172 when bytes[1] is >= 16 and <= 31 => false,
                192 when bytes[1..] is [0, 0 or 2, _] or [88, 99, _] or [168, _, _] => false,
                198 when bytes[1..] is [18 or 19, _, _] or [51, 100, _] => false,
                203 when bytes[1..] is [0, 113, _] => false,
                _ => true
            };
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && bytes[0] is >= 0x20 and <= 0x3f &&
            bytes is not [0x20, 0x01, <= 0x01, ..] and not [0x20, 0x01, 0x0d, 0xb8, ..] and
            not [0x20, 0x02, ..] and not [0x3f, 0xff, <= 0x0f, ..];
    }

    private sealed class NonPublicAddressException() : Exception("Le site ne désigne pas exclusivement des adresses Internet publiques.");
}
