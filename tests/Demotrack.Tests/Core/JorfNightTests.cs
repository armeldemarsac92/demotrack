using Demotrack.Core.Llm;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Demotrack.Core;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Du fichier du jour aux faits publiés, en passant par les réponses du LLM.
public sealed class JorfNightTests
{
    private const string Title = "Arrêté du 21 août 2000 portant nomination du directeur de l'école du Val";

    [Fact]
    public async Task AnAnswerReplacesTheProvisionalReadingAtTheNextBuild()
    {
        await using var night = await Nights.StartAsync();
        await night.DeliverAsync("JORF_20000829-000000", Article("JORFARTI000000000001", Title, "2000-08-29", "M. Joël LE LEUR, ingénieur, est nommé sous-directeur à l'administration centrale à compter du 1er septembre 2000."));
        // Le motif lit la fonction d'un bloc, sans l'organisme. Rien n'attend la réponse pour paraître.
        Assert.Equal(["Joël LE LEUR|sous-directeur à l'administration centrale||2000-09-01"], await night.FactsAsync());

        await night.AskAsync();
        var question = Assert.Single(night.Readings);
        night.Answer(question.Input, new { ligne = 1, nom = "LE LEUR", prenoms = "Joël", fonction = "sous-directeur", organisme = "administration centrale", date = "à compter du 1er septembre 2000" });
        await night.AskAsync();
        Assert.Equal(["Joël LE LEUR|sous-directeur|administration centrale|2000-09-01"], await night.FactsAsync());
        // La question n'est jamais reposée, et le fichier n'est plus relu.
        Assert.Single(night.Readings);
        Assert.Equal("0", Assert.Single(await night.Fixture.ReadAsync<string>("SELECT coalesce(reading->>'en attente', '0') FROM core.document")));
        await night.Fixture.BuildAsync();
        Assert.Equal(1, Assert.Single(await night.Fixture.ReadAsync<long>("SELECT count(*) FROM live.episode")));
        // Une personne, un organisme et un fait : les articles à lire ne sont pas des lignes de la source.
        Assert.Equal(3, Assert.Single(await night.Fixture.ReadAsync<long>("SELECT (measures->'volumes'->>'jorf')::bigint FROM core.build")));
    }

    [Fact]
    public async Task AnUnreadableAnswerKeepsTheProvisionalReading()
    {
        await using var night = await Nights.StartAsync();
        await night.DeliverAsync("JORF_20000829-000000", Article("JORFARTI000000000001", Title, "2000-08-29", "M. Joël LE LEUR, ingénieur, est nommé sous-directeur à l'administration centrale."));
        var provisional = await night.FactsAsync();
        Assert.Single(provisional);
        await night.AskAsync();
        night.Llm.Answer(night.Last, null);
        await night.AskAsync();
        Assert.Equal(provisional, await night.FactsAsync());
        Assert.Single(night.Readings);
        Assert.Equal("1", Assert.Single(await night.Fixture.ReadAsync<string>("SELECT reading->>'illisibles : 2000' FROM core.document")));
    }

    [Fact]
    public async Task AnUnreadableFileLeavesTheOtherQuestionsAsked()
    {
        await using var night = await Nights.StartAsync();
        await night.Fixture.DeliverAsync("hatvp", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Régie des eaux;2020-03-01");
        await night.DeliverAsync("JORF_20000829-000000", Article("JORFARTI000000000001", Title, "2000-08-29", "M. Joël LE LEUR, ingénieur, est nommé sous-directeur à l'administration centrale."));
        Directory.Delete(Path.Combine(night.Fixture.Folder, "jorf"), recursive: true);
        Assert.StartsWith("jorf : ", (await Assert.ThrowsAsync<InvalidOperationException>(night.AskAsync)).Message, StringComparison.Ordinal);
        Assert.Contains(night.Llm.Lots.Values.SelectMany(l => l.Values), q => q.Input.Contains("Régie des eaux", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACorrectionReplacesTheFactAndKeepsBothPieces()
    {
        await using var night = await Nights.StartAsync();
        await night.DeliverAsync("JORF_20000829-000000", Article("JORFARTI000000000001", Title, "2000-08-29", "M. Le Leur (Joël), 12, rue de l'Essai, 99999 Essai, est nommé directeur de l'école du Val.", "Mme Fictive (Alix) est nommée directrice adjointe de l'école du Val."));
        await night.AskAsync();
        night.Answer(night.Last, Named("Le Leur", "Joël", 1), Named("Fictive", "Alix", 2));
        await night.AskAsync();
        Assert.Equal(["Alix Fictive|directeur|école du Val|", "Joël Le Leur|directeur|école du Val|"], await night.FactsAsync());

        await night.DeliverAsync("JORF_20000923-000000", Article("JORFARTI000000000002", Title + " (rectificatif)", "2000-09-23",
            "Rectificatif au Journal officiel du 29 août 2000, page 13320, au lieu de : « Le Leur (Joël), 12, rue de l'Essai, 99999 Essai », lire : « Le Meur (Joël), 14, rue de l'Essai, 99999 Essai »."));
        await night.AskAsync();
        Assert.Contains("Le Meur (Joël)", night.Last, StringComparison.Ordinal);
        night.Answer(night.Last, Named("Le Meur", "Joël", 1), Named("Fictive", "Alix", 2));
        await night.AskAsync();
        Assert.Equal(["Alix Fictive|directeur|école du Val|", "Joël Le Meur|directeur|école du Val|", "Joël Le Meur|directeur|école du Val|"], await night.FactsAsync());

        // Les deux pièces donnent son adresse : aucun extrait ne la publie.
        await night.Fixture.BuildAsync();
        var proofs = await night.Fixture.ReadAsync<string>("""
            SELECT split_part(v.page, '/', 6) || '|' || d.external_id || '|' || v.excerpt FROM live.episode_evidence v JOIN live.episode e ON e.id = v.episode_id JOIN live.person p ON p.id = e.person_id
                JOIN core.document d ON d.id = v.document_id WHERE p.name = 'Joël Le Meur' ORDER BY 1
            """);
        Assert.Equal(["JORFARTI000000000001|JORF_20000829-000000|M. Le Leur (Joël), est nommé directeur de l'école du Val.",
            "JORFARTI000000000002|JORF_20000923-000000|au lieu de : « Le Leur (Joël) », lire : « Le Meur (Joël) »"], proofs);
        Assert.DoesNotContain(await night.Fixture.ReadAsync<string>("SELECT excerpt FROM core.activity UNION ALL SELECT excerpt FROM core.claim UNION ALL SELECT excerpt FROM core.person_mention"), e => e.Contains("rue", StringComparison.Ordinal));
        Assert.Equal(2, Assert.Single(await night.Fixture.ReadAsync<long>("SELECT count(*) FROM live.episode")));

        static object Named(string family, string given, int line) => new { ligne = line, nom = family, prenoms = given, fonction = "directeur", organisme = "école du Val" };
    }

    [Theory]
    [InlineData("au lieu de : << M. Lambert (Frédéric) >>, lire : << M. Lamberty (Frédéric) >>.", "M. Lambert (Frédéric)", "M. Lamberty (Frédéric)")]
    [InlineData("Au lieu de lire : « 7 octobre 2025 », lire : « 7 novembre 2025 ».", "7 octobre 2025", "7 novembre 2025")]
    [InlineData("après : « M. Guichard (Patrick) », ajouter : « M. Lapeyre (Michel) ».", "M. Guichard (Patrick)", "M. Guichard (Patrick), M. Lapeyre (Michel)")]
    public void ACorrectionSaysWhatItReplaces(string line, string old, string corrected)
    {
        var read = JorfRows.ReadCorrection(new("JORFARTI1", "T", Title + " (rectificatif)", null, "2000-08-21", "2000-09-23", [line]));
        Assert.Equal([old, corrected], Assert.Single(read!.Changes)[..2]);
        Assert.Null(JorfRows.ReadCorrection(new("JORFARTI1", "T", Title, null, "2000-08-21", "2000-09-23", [line])));
    }

    private static string Article(string id, string title, string published, params string[] lines) => $"""
        <ARTICLE><META><META_COMMUN><ID>{id}</ID></META_COMMUN></META><CONTEXTE><TEXTE cid="JORFTEXT{id[8..]}" nor="MENS0002044A" nature="ARRETE" date_publi="{published}" date_signature="2000-08-21">
        <TITRE_TXT id_txt="JORFTEXT{id[8..]}">{title}</TITRE_TXT></TEXTE></CONTEXTE><BLOC_TEXTUEL><CONTENU>{string.Concat(lines.Select(l => $"<p>{l}</p>"))}</CONTENU></BLOC_TEXTUEL></ARTICLE>
        """;

    private sealed record Nights(Fixture Fixture) : IAsyncDisposable
    {
        internal BatchesTests.FakeProvider Llm { get; } = new();
        // Les articles à lire, sans les noms d'organismes à classer.
        internal Question[] Readings => [.. Llm.Lots.Values.SelectMany(l => l.Values).Where(q => q.PromptVersion == JorfReading.Version)];
        internal string Last => Readings[^1].Input;

        internal static async Task<Nights> StartAsync() => new(await Fixture.CreateAsync());

        internal async Task DeliverAsync(string name, string article)
        {
            using var file = new MemoryStream();
            using (var gzip = new GZipStream(file, CompressionMode.Compress, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "jorf/article/a.xml") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(article)) });
            file.Position = 0;
            await EvidenceTests.StoreAsync(Fixture, new Jorf(), name, file);
            Assert.All(await Fixture.ReadAsync(new Jorf()), read => Assert.Null(read.Error));
        }

        internal Task AskAsync() => Night.AskAsync(Fixture.Database.Source, Fixture.Files, [new Jorf()], Llm, Fixture.Clock, default);

        internal void Answer(string input, params object[] measures)
        {
            var all = new[] { "civilite", "qualite", "organisme_deduit", "lieu", "date", "fonction_precedente" }.ToDictionary(n => n, _ => (object?)null);
            Llm.Answer(input, JsonSerializer.Serialize(new { mesures = measures.Select(m => new Dictionary<string, object?>(all) { ["mesure"] = "nomination" }
                .Concat(m.GetType().GetProperties().Select(p => new KeyValuePair<string, object?>(p.Name, p.GetValue(m)))).GroupBy(v => v.Key).ToDictionary(v => v.Key, v => v.Last().Value)) }));
        }

        internal Task<string[]> FactsAsync() => Fixture.ReadAsync<string>("""
            SELECT p.raw_name || '|' || c.title || '|' || coalesce(o.label, '') || '|' || coalesce(c.starts_on::text, '')
            FROM core.claim c JOIN core.person_mention p ON p.id = c.person_id LEFT JOIN core.org_mention o ON o.id = c.org_id ORDER BY 1
            """);

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
