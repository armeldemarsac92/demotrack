using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ResumedTests
{
    private const string File = "abcdefghij";

    [Theory]
    [InlineData(3, "0 3 6 9")] // Le serveur coupe après trois caractères, à chaque réponse.
    [InlineData(10, "0 3 8")] // Il ne coupe que la première, puis rend des tranches entières.
    public async Task ACutDownloadGoesOnWhereItStopped(int piece, string expected)
    {
        var (text, asked) = await DownloadAsync("\"v1\"", "\"v1\"", piece);
        Assert.Equal((File, expected), (text, asked));
    }

    [Theory]
    [InlineData("\"v2\"", 3)] // Le fichier a changé entre-temps : mélanger les deux versions serait faux.
    [InlineData("\"v1\"", 0)] // Le serveur n'envoie plus rien.
    public async Task ACutDownloadThatCannotGoOnFails(string later, int piece) =>
        await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync("\"v1\"", later, piece));

    private static async Task<(string Text, string Asked)> DownloadAsync(string tag, string later, int piece = 3)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var asked = new List<int>();
        var server = ServeAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var address = $"http://{listener.LocalEndpoint}/";
        using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(new Resumed(client, address, response, TimeSpan.Zero, slice: 5));
        return (await reader.ReadToEndAsync(), string.Join(' ', asked));

        async Task ServeAsync()
        {
            while (true)
            {
                using var socket = await listener.AcceptSocketAsync();
                var buffer = new byte[4096];
                var request = Encoding.ASCII.GetString(buffer, 0, await socket.ReceiveAsync(buffer));
                var range = Regex.Match(request, @"bytes=(\d+)-(\d*)");
                var from = range.Success ? int.Parse(range.Groups[1].Value) : 0;
                var (current, size) = asked.Count == 0 ? (tag, 3) : (later, piece);
                asked.Add(from);
                var partial = from > 0 && request.Contains($"If-Range: {current}", StringComparison.Ordinal);
                var body = partial ? File[from..(int.Parse(range.Groups[2].Value) + 1)] : File;
                await socket.SendAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\nAccept-Ranges: bytes\r\nETag: {current}\r\nContent-Length: {body.Length}\r\n"
                    + (partial ? $"Content-Range: bytes {from}-{from + body.Length - 1}/{File.Length}\r\n" : "") + $"Connection: close\r\n\r\n{body[..Math.Min(size, body.Length)]}"));
                socket.Shutdown(SocketShutdown.Send);
            }
        }
    }
}
