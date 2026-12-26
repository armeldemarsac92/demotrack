using System.Net;
using System.Net.Http.Headers;

namespace Demotrack.Core.Collect;

// Un téléchargement coupé en route reprend là où il s'est arrêté, si le serveur le permet et si le fichier n'a pas changé (ETag).
// L'Assemblée coupe ainsi son fichier de réunions de 38 Mo, chaque fois à un endroit différent, et refuse souvent une grande suite mais rarement une tranche.
internal sealed class Resumed(HttpClient client, string address, HttpResponseMessage first, TimeSpan pause, int slice = 4 << 20) : Stream
{
    // Les reprises de suite qui n'apportent rien.
    private const int Tries = 10;
    private readonly long? length = first.Content.Headers.ContentLength;
    private readonly EntityTagHeaderValue? version = first.Headers.AcceptRanges.Contains("bytes") && first.Headers.ETag is { IsWeak: false } tag ? tag : null;
    private HttpResponseMessage current = first;
    private bool resumed;
    private Stream? content;
    private long position, resumedAt = -1;
    private int stuck;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            try
            {
                content ??= await current.Content.ReadAsStreamAsync(cancellationToken);
                var read = await content.ReadAsync(buffer, cancellationToken);
                position += read;
                // La fin d'une tranche n'est pas la fin du fichier.
                if (read > 0 || buffer.IsEmpty || !resumed || position == length)
                    return read;
                if (!await ResumeAsync(cancellationToken))
                    throw new InvalidDataException($"{address} : le fichier a changé pendant le téléchargement.");
            }
            catch (IOException) when (version is not null && length > position && (position > resumedAt || stuck < Tries))
            {
                stuck = position > resumedAt ? 1 : stuck + 1;
                resumedAt = position;
                if (stuck > 1)
                    await Task.Delay(pause, cancellationToken);
                if (!await ResumeAsync(cancellationToken))
                    throw;
            }
        }
    }

    private async Task<bool> ResumeAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { Range = new(position, Math.Min(position + slice, length!.Value) - 1), IfRange = new(version!) } };
        var next = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (next.StatusCode != HttpStatusCode.PartialContent || next.Content.Headers.ContentRange?.From != position)
        {
            next.Dispose();
            return false;
        }
        if (resumed)
            current.Dispose();
        (current, content, resumed) = (next, null, true);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && resumed)
            current.Dispose();
        base.Dispose(disposing);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
