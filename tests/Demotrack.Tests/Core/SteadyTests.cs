using System.Net;
using System.Net.Sockets;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SteadyTests
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(1);

    // Le serveur envoie l'en-tête et un premier morceau, puis se tait sans fermer.
    [Fact]
    public async Task AFrozenDownloadFails()
    {
        var failure = await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync(pieces: 1, TimeSpan.Zero));
        Assert.Contains("Plus rien reçu", failure.ToString());
    }

    // Le téléchargement entier dure plus que le silence permis.
    [Fact]
    public async Task ASlowButSteadyDownloadSucceeds() => Assert.Equal("..........", await DownloadAsync(pieces: 10, TimeSpan.FromMilliseconds(150)));

    private static async Task<string> DownloadAsync(int pieces, TimeSpan pause)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var over = new CancellationTokenSource();
        var server = ServeAsync();
        try
        {
            using var client = new HttpClient(Steady.Handler(Silence)) { Timeout = TimeSpan.FromMinutes(1) };
            using var response = await client.GetAsync($"http://{listener.LocalEndpoint}/", HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await over.CancelAsync();
            await server;
        }

        async Task ServeAsync()
        {
            using var socket = await listener.AcceptSocketAsync();
            await socket.ReceiveAsync(new byte[4096]);
            await socket.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n"u8.ToArray());
            for (var sent = 0; sent < pieces; sent++)
            {
                await Task.Delay(pause);
                await socket.SendAsync("."u8.ToArray());
            }
            await Task.Delay(Timeout.Infinite, over.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
