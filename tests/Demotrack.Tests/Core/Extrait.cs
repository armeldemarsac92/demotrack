using System.Formats.Tar;
using System.IO.Compression;

namespace Demotrack.Tests.Core;

// Extraits réels des sources, dans tests/Demotrack.Tests/Core/Extraits.
internal static class Extrait
{
    private static readonly string Folder = Path.Combine(SchemaTests.Root(), "tests", "Demotrack.Tests", "Core", "Extraits");

    internal static byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(Folder, name));

    internal static Stream Zip(string name) => Zip("", name);

    internal static Stream ZipFolder(string folder) => Zip(folder,
        [.. Directory.GetFiles(Path.Combine(Folder, folder), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(Path.Combine(Folder, folder), file).Replace('\\', '/'))]);

    internal static Stream TarFolder(string folder)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            TarFile.CreateFromDirectory(Path.Combine(Folder, folder), gzip, includeBaseDirectory: true);
        output.Position = 0;
        return output;
    }

    private static Stream Zip(string folder, params string[] names)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Bytes(Path.Combine(folder, name)));
            }
        output.Position = 0;
        return output;
    }
}
