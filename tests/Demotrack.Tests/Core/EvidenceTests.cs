using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using System.Xml.XPath;
using Dapper;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Ouvre chaque preuve publiée dans le fichier conservé, sans passer par les lecteurs.
public sealed class EvidenceTests
{
    [Fact]
    public async Task EveryPublishedProofOpensWhereItSaysInTheStoredFile()
    {
        await using var fixture = await Fixture.CreateAsync();
        await StoreAsync(fixture, new Dila(), "annuaire", Extrait.Zip("dila.json"));
        await StoreAsync(fixture, new Assemblee(), "AMO30", Extrait.ZipFolder("assemblee"));
        await StoreAsync(fixture, new Senat(), "export_sens", Extrait.Zip("export_sens.sql"));
        await StoreAsync(fixture, new Hatvp(), "declarations.xml", new MemoryStream(Extrait.Bytes("hatvp.xml")));
        await StoreAsync(fixture, new Jorf(), "JORF_20261223-220122", Extrait.TarFolder("jorf"));
        Assert.All(await fixture.ReadAsync(new Dila(), new Assemblee(), new Senat(), new Hatvp(), new Jorf()), read => Assert.Null(read.Error));
        await fixture.BuildAsync();

        Assert.Empty(await fixture.ReadAsync<string>("SELECT title FROM live.episode e WHERE NOT EXISTS (SELECT FROM live.episode_evidence WHERE episode_id = e.id)"));
        var proofs = await ProofsAsync(fixture);
        Assert.Equal(["assemblee", "dila", "hatvp", "jorf", "senat"], proofs.Select(p => p.Source).Distinct().Order());
        Assert.InRange(proofs.Length, 20, int.MaxValue);
        Assert.Equal("", string.Join('\n', proofs.Select(p => Passage.Missing(() => fixture.Files.Read(p.Source, p.Sha256), p.Locator, p.Excerpt, p.Starts, p.Ends)).OfType<string>()));
        Assert.All(proofs, proof => Assert.StartsWith("https://", proof.Url, StringComparison.Ordinal));
        // Un mauvais repère se voit.
        var first = proofs.First(p => p.Source == "senat" && p.Starts is not null);
        Assert.NotNull(Passage.Missing(() => fixture.Files.Read(first.Source, first.Sha256), "export_sens.sql#L1", first.Excerpt, first.Starts, first.Ends));
    }

    internal sealed record Shown(string Source, string Sha256, string Url, string Locator, string Excerpt, string? Starts, string? Ends);

    private static Task<Shown[]> ProofsAsync(Fixture fixture) => fixture.ReadAsync<Shown>("""
        SELECT v.source, d.sha256, coalesce(v.page, d.url) AS url, v.locator, v.excerpt, c.starts_raw AS starts, c.ends_raw AS ends
        FROM live.episode_evidence v JOIN core.document d ON d.id = v.document_id JOIN core.claim c ON c.id = v.claim_id
        """);

    internal static async Task StoreAsync(Fixture fixture, Source source, string name, Stream content)
    {
        var (sha256, bytes) = await fixture.Files.SaveAsync(source.Name, content, default);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            INSERT INTO core.document (id, source, external_id, sha256, url, license, published_on, byte_count, fetched_at, checked_at)
            VALUES (gen_random_uuid(), @source, @name, @sha256, 'https://exemple.test', @License, '2026-12-23', @bytes, now(), now())
            """, new { source = source.Name, name, sha256, source.License, bytes });
    }
}

// Suit un repère dans un fichier source et vérifie que l'extrait s'y trouve.
internal static class Passage
{
    // Rend ce qui manque, ou rien. Les dates doivent être à l'endroit cité, les autres mots dans le fichier :
    // le nom d'un organisme est souvent dans une autre partie que la ligne qui le cite.
    internal static string? Missing(Func<Stream> open, string locator, string excerpt, params string?[] dates)
    {
        var (passage, whole) = Open(open, locator);
        if (passage is null)
            return $"{locator} : repère introuvable";
        if (dates.OfType<string>().FirstOrDefault(d => !Flat(passage).Contains(Flat(d), StringComparison.Ordinal)) is { } date)
            return $"{locator} : « {date} » absent du passage";
        string[] added = ["depuis", "jusqu", "le", "a", "au", "activite", "professionnelle", "conseil", "direction", "mandat", "electif", "participation", "financiere",
            // Un mandat de député dit l'assemblée par son type ou par sa table, pas toujours en toutes lettres.
            "depute", "assemblee", "nationale", "senat", "parlement", "europeen", "suppleant"];
        var known = Flat(whole).Split(' ').ToHashSet();
        return Flat(excerpt).Split(' ').FirstOrDefault(word => !known.Contains(word) && !added.Contains(word)) is { } missing ? $"{locator} : « {missing} » absent du fichier" : null;
    }

    private static (string? Passage, string Whole) Open(Func<Stream> open, string locator)
    {
        using var content = open();
        if (locator.StartsWith("JORFARTI", StringComparison.Ordinal))
        {
            using var tar = new TarReader(new GZipStream(content, CompressionMode.Decompress));
            while (tar.GetNextEntry() is { } entry)
                if (entry.Name.EndsWith(locator.Split(',')[0] + ".xml", StringComparison.Ordinal))
                    return (Untagged(entry.DataStream!) is var text ? text : "", text);
            return (null, "");
        }
        if (locator.StartsWith("/declarations", StringComparison.Ordinal))
        {
            var found = XDocument.Load(content).XPathSelectElement(locator);
            return (found?.ToString(), found?.AncestorsAndSelf("declaration").First().ToString() ?? "");
        }
        var copy = new MemoryStream();
        content.CopyTo(copy);
        using var zip = new ZipArchive(copy);
        var parts = locator.Split('#');
        var file = zip.Entries.First(e => parts.Length == 1 || e.FullName == parts[0]);
        var body = Text(file);
        if (parts.Length == 2 && parts[1].StartsWith('L'))
            return (body.Split('\n').ElementAtOrDefault(int.Parse(parts[1][1..]) - 1), body);
        using var json = JsonDocument.Parse(body);
        JsonElement? at = json.RootElement;
        foreach (var step in parts[^1].Split('/').Skip(1))
            at = at is not { } here ? null
                : here.ValueKind == JsonValueKind.Array ? here.EnumerateArray().Skip(int.Parse(step)).Cast<JsonElement?>().FirstOrDefault()
                // Une liste d'un seul élément est écrite sans crochets.
                : here.TryGetProperty(step, out var next) ? next : step == "0" ? here : null;
        return (at?.ToString(), parts.Length == 1 ? at?.ToString() + body : body + string.Join(' ', zip.Entries.Where(e => e.FullName.Contains("organe", StringComparison.Ordinal)
            // Un suppléant est cité par son numéro : son nom est dans sa propre fiche.
            || e.FullName.StartsWith("json/acteur/", StringComparison.Ordinal) && at?.ToString().Contains(Path.GetFileNameWithoutExtension(e.Name), StringComparison.Ordinal) == true).Select(Text)));
    }

    // Le texte d'un article, sans ses balises : « 1<sup>er</sup> » se lit « 1er ».
    private static string Untagged(Stream xml)
    {
        using var reader = new StreamReader(xml);
        return System.Text.RegularExpressions.Regex.Replace(reader.ReadToEnd().Replace("<sup>", "", StringComparison.Ordinal).Replace("</sup>", "", StringComparison.Ordinal), "<[^>]*>", " ");
    }

    private static string Text(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string Flat(string text) => Demotrack.Core.Build.Names.Label(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Unescape(Safe(text))));

    // Les \u00e9 du JSON sont décodés, les autres barres obliques inverses gardées telles quelles.
    private static string Safe(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\\(?!u[0-9a-fA-F]{4})", @"\\\\");
}
