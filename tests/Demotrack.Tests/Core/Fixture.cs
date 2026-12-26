using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Xunit;

namespace Demotrack.Tests.Core;

internal sealed class Fixture : IAsyncDisposable
{
    internal string Folder { get; } = Directory.CreateTempSubdirectory("demotrack-").FullName;
    internal required CoreDatabase Database { get; init; }
    internal FakeWeb Web { get; } = new();
    internal Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
    internal FileStore Files => new(Folder);

    internal static async Task<Fixture> CreateAsync() => new() { Database = await CoreDatabase.CreateAsync() };

    internal async Task<IReadOnlyList<FetchResult>> FetchAsync(bool force, params Source[] sources)
    {
        using var client = new HttpClient(Web, disposeHandler: false);
        return await new Fetcher(Database.Source, Files, client, Clock).RunAsync(sources, force, default);
    }

    internal Task<IReadOnlyList<ReadResult>> ReadAsync(params Source[] sources) =>
        new Reader(Database.Source, Files).RunAsync(sources, default);

    // Publie une édition datée, puis la collecte et la lit.
    internal async Task<ReadResult> DeliverAsync(string source, DateOnly date, string content, int version = 1)
    {
        var url = $"https://exemple.test/{source}/{date:yyyy-MM-dd}";
        Web.Pages[url] = content;
        var connector = new FakeSource(source, new RemoteFile(source, url, date)) { Version = version };
        Assert.Null(Assert.Single(await FetchAsync(true, connector)).Error);
        return Assert.Single(await ReadAsync(connector));
    }

    internal Task<long> BuildAsync() => new Builder(Database.Source, Files, Clock).RunAsync(default);

    internal async Task<T[]> ReadAsync<T>(string sql)
    {
        await using var db = await Database.Source.OpenConnectionAsync();
        return [.. await db.QueryAsync<T>(sql)];
    }

    // Toutes les lignes d'un schéma, dans un ordre fixe.
    internal async Task<string> DumpAsync(string schema)
    {
        var rows = new List<string>();
        foreach (var table in await ReadAsync<string>($"SELECT tablename::text FROM pg_tables WHERE schemaname = '{schema}' ORDER BY 1"))
            rows.AddRange(await ReadAsync<string>($"SELECT '{table} ' || to_jsonb(t)::text FROM {schema}.{table} t ORDER BY 1"));
        return string.Join('\n', rows);
    }

    public async ValueTask DisposeAsync()
    {
        Directory.Delete(Folder, recursive: true);
        await Database.DisposeAsync();
    }
}

internal sealed class Copy(Source reader, RemoteFile file) : Source
{
    internal override string Name => reader.Name;
    internal override string License => reader.License;
    internal override int ReaderVersion => reader.ReaderVersion;
    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>([file]);
    internal override IEnumerable<Row> Read(Stream content, Edition edition) => reader.Read(content, edition);
}
