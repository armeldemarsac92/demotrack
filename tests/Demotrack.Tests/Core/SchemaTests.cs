using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Core;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SchemaTests
{
    [Fact]
    public async Task OneCommandPreparesAnEmptyDatabaseAndCanBeRepeated()
    {
        await using var database = await CoreDatabase.CreateAsync(prepare: false);
        await Database.PrepareAsync(database.Source, default);
        await Database.PrepareAsync(database.Source, default);

        await using var db = await database.Source.OpenConnectionAsync();
        var tables = (await db.QueryAsync<string>("""
            SELECT table_schema || '.' || table_name FROM information_schema.tables
            WHERE table_schema IN ('core', 'live') AND table_type = 'BASE TABLE' ORDER BY 1
            """)).ToArray();
        Assert.Equal([
            "core.activity", "core.build", "core.claim", "core.document", "core.llm_answer", "core.org_mention",
            "core.override", "core.participation", "core.person_mention", "core.withdrawal",
            "live.edge", "live.episode", "live.episode_evidence", "live.org", "live.org_member", "live.org_redirect", "live.passage",
            "live.person", "live.person_member", "live.person_redirect", "live.role_held", "live.search_entry"], tables);
    }

    [Fact]
    public async Task AnOlderDatabaseReceivesItsMissingColumn()
    {
        await using var database = await CoreDatabase.CreateAsync();
        await using var db = await database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("ALTER TABLE core.activity DROP since_build, DROP until_build; ALTER TABLE core.participation DROP since_build, DROP until_build");
        await Database.PrepareAsync(database.Source, default);
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*)::int FROM information_schema.columns WHERE table_schema = 'core' AND column_name IN ('since_build', 'until_build')"));
    }

    [Fact]
    public async Task TheDatabaseHoldsNoFunctionTriggerOrView()
    {
        await using var database = await CoreDatabase.CreateAsync();
        await using var db = await database.Source.OpenConnectionAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname IN ('core', 'live'))
                 + (SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal)
                 + (SELECT count(*) FROM pg_views WHERE schemaname IN ('core', 'live'))
            """));
    }

    // Sans index, relire 8 593 fichiers parcourait cinq tables entières à chaque fois : sept heures.
    [Theory]
    [InlineData("person_mention")]
    [InlineData("org_mention")]
    [InlineData("claim")]
    [InlineData("activity")]
    [InlineData("participation")]
    public async Task TheRowsOfADocumentAreFoundWithoutReadingTheWholeTable(string table)
    {
        await using var database = await CoreDatabase.CreateAsync();
        await using var db = await database.Source.OpenConnectionAsync();
        // Une table vide se parcourt toujours : l'index n'est choisi que si le parcours complet est écarté.
        var plan = await db.QueryAsync<string>($"SET enable_seqscan = off; EXPLAIN DELETE FROM core.{table} WHERE document_id = '00000000-0000-0000-0000-000000000000'");
        Assert.Contains($"{table}_document", string.Join('\n', plan), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCoreNeverRefersToTheOldEngine()
    {
        var files = Directory.GetFiles(Path.Combine(Root(), "backend", "Core"), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        Assert.Empty(files.SelectMany(file => ForbiddenReferences(File.ReadAllText(file)).Select(found => $"{Path.GetFileName(file)} : {found}")));
    }

    [Fact]
    public void TheLinksNeverNameASource()
    {
        // Les classes qui lisent une source, prises dans leur dossier : une source nouvelle est refusée sans toucher à ce test.
        var readers = Directory.GetFiles(Path.Combine(Root(), "backend", "Core", "Sources"), "*.cs").SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\b(?:class|record|enum|struct)\s+([A-Z]\w+)")).Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("Groupes", readers);
        var code = File.ReadAllText(Path.Combine(Root(), "backend", "Core", "Build", "Edges.cs"));
        Assert.DoesNotContain("Sources", code, StringComparison.Ordinal);
        Assert.DoesNotContain(Regex.Matches(code, @"\b([A-Z]\w+)\."), m => readers.Contains(m.Groups[1].Value));
    }

    [Theory]
    [InlineData("using Demotrack.Canonical;", true)]
    [InlineData("using Demotrack.Canonical.Ingestion;", true)]
    [InlineData("var store = new Graph.GraphStore();", true)]
    [InlineData("// Copié de Canonical/OrganizationNames.cs", false)]
    [InlineData("var canonical = 1;", false)]
    public void AForbiddenReferenceIsDetected(string code, bool forbidden) =>
        Assert.Equal(forbidden, ForbiddenReferences(code).Length > 0);

    private static string[] ForbiddenReferences(string code) =>
        [.. Regex.Matches(Regex.Replace(code, @"//[^\n]*", ""), @"\b(Canonical|Graph)\s*[.;]").Select(m => m.Value)];

    internal static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "AGENTS.md")))
            folder = folder.Parent;
        return folder.FullName;
    }
}
