using System.IO.Compression;
using System.Security.Cryptography;

namespace Demotrack.Core.Collect;

// Les fichiers sources, compressés, rangés par source et par empreinte du contenu d'origine.
internal sealed class FileStore(string root)
{
    internal static FileStore Open(IConfiguration configuration) => new(configuration["Demotrack:Files"] ?? "fichiers");

    private string PathOf(string source, string sha256) => Path.Combine(root, source, sha256 + ".gz");

    internal Stream Read(string source, string sha256) =>
        new GZipStream(File.OpenRead(PathOf(source, sha256)), CompressionMode.Decompress);

    internal async Task<(string Sha256, long Bytes)> SaveAsync(string source, Stream content, CancellationToken token)
    {
        Directory.CreateDirectory(Path.Combine(root, source));
        var temporary = Path.Combine(root, source, $".{Guid.NewGuid():N}");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytes = 0;
            await using (var file = new GZipStream(File.Create(temporary), CompressionLevel.Fastest))
            {
                var buffer = new byte[1 << 17];
                int read;
                while ((read = await content.ReadAsync(buffer, token)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    bytes += read;
                }
            }
            var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            File.Move(temporary, PathOf(source, sha256), overwrite: true);
            return (sha256, bytes);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
