using System.IO.Compression;

namespace Demotrack.Tests.Core;

// Extraits réels des sources, dans tests/Demotrack.Tests/Core/Extraits.
internal static class Extrait
{
    internal static byte[] Bytes(string name) =>
        File.ReadAllBytes(Path.Combine(SchemaTests.Root(), "tests", "Demotrack.Tests", "Core", "Extraits", name));

    internal static Stream Zip(params string[] names)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Bytes(name));
            }
        output.Position = 0;
        return output;
    }
}
