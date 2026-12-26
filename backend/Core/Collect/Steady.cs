using System.Net.Sockets;

namespace Demotrack.Core.Collect;

// Une connexion muette trop longtemps échoue. HttpClient.Timeout ne le fait pas : il ne couvre plus la lecture du contenu une fois l'en-tête reçu.
internal sealed class Steady(Socket socket, TimeSpan silence) : NetworkStream(socket, ownsSocket: true)
{
    internal static SocketsHttpHandler Handler(TimeSpan silence) => new()
    {
        ConnectCallback = async (context, token) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(context.DnsEndPoint, token);
                return new Steady(socket, silence);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(silence);
        try
        {
            return await base.ReadAsync(buffer, patience.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"Plus rien reçu depuis {silence.TotalSeconds:0} secondes.");
        }
    }
}
