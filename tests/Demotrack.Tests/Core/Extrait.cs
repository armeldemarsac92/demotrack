using System.Formats.Tar;
using System.IO.Compression;

namespace Demotrack.Tests.Core;

// Extraits réels des sources, dans tests/Demotrack.Tests/Core/Extraits.
internal static class Extrait
{
    private static readonly string Folder = Path.Combine(SchemaTests.Root(), "tests", "Demotrack.Tests", "Core", "Extraits");

    internal static byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(Folder, name));

    internal static Stream Zip(string name) => Zip("", null, name);

    // edit : pour imaginer une édition suivante.
    internal static Stream ZipFolder(string folder, Func<string, string>? edit = null) => Zip(folder, edit,
        [.. Directory.GetFiles(Path.Combine(Folder, folder), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(Path.Combine(Folder, folder), file).Replace('\\', '/'))]);

    internal static Stream ZipOf(string name, string text)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry(name).Open()))
            writer.Write(text);
        output.Position = 0;
        return output;
    }

    internal static Stream TarFolder(string folder)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            TarFile.CreateFromDirectory(Path.Combine(Folder, folder), gzip, includeBaseDirectory: true);
        output.Position = 0;
        return output;
    }

    private static Stream Zip(string folder, Func<string, string>? edit, params string[] names)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                var bytes = Bytes(Path.Combine(folder, name));
                entry.Write(edit is null ? bytes : System.Text.Encoding.UTF8.GetBytes(edit(System.Text.Encoding.UTF8.GetString(bytes))));
            }
        output.Position = 0;
        return output;
    }
}
