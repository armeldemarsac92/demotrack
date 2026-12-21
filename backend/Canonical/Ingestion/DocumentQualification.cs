using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// A qualification may exercise an unregistered producer. Never substitute its
// permissions for those of a real adapter, or transfer on an approval alone.
internal static class DocumentQualification
{
    internal const string Grants = "Canonical:DocumentAnalysis:Qualifications";

    internal static IEnumerable<DocumentBatchSource> Sources(IConfiguration configuration)
    {
        foreach (var source in configuration.GetSection(Grants).GetChildren()
            .Select(g => g["Source"]).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(source) || SourceCatalog.Find(source) is not null)
                continue;
            yield return new DocumentBatchSource(source, configuration, (db, ids, token) =>
                BatchDocument.AllowedAsync(db, source, ids, doc => Permitted(configuration, db.Database, source, doc), token));
        }
    }

    private static bool Permitted(IConfiguration configuration, string database, string source, BatchDocument document)
    {
        if (!database.StartsWith("demotrack_qualification_", StringComparison.Ordinal))
            return false;
        var id = document.Id.ToString(CultureInfo.InvariantCulture);
        var grant = DocumentTransfer.Find(configuration, Grants, id, document.Sha256,
            extraFields: ["Database", "Source", "InputSha256"]);
        if (!document.Permits(grant) || JsonElement.Parse(document.Input).TryGetProperty("RequiresPermission", out var flag)
            && flag.ValueKind != JsonValueKind.False)
            return false;
        var entry = configuration.GetSection(Grants).GetChildren().SingleOrDefault(g => g["Id"] == id && g["Sha256"] == document.Sha256);
        return entry?["Database"] == database && entry["Source"] == source && entry["InputSha256"] == document.InputSha256;
    }

    internal static async Task<string> ReadAsync(IServiceProvider services, DocumentApproval approval,
        Guid? rawAttemptId, CancellationToken token)
    {
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        var source = await db.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT source FROM ingestion.available_document_reading
            WHERE (id, sha256, input_sha256) = (@DocumentId, @Sha256, @InputSha256)
            """, approval, cancellationToken: token));
        if (source is null)
            return "withdrawn";

        var policy = services.GetServices<DocumentBatchSource>().SingleOrDefault(s => s.Source == source);
        var allowed = policy is not null && policy.CanSubmit() &&
            (await policy.Allowed(db, [approval.DocumentId], token)).Contains(approval.DocumentId);
        return await services.GetRequiredService<DocumentExtraction>().ForTransfer(allowed).RunAsync(approval, token, rawAttemptId);
    }
}
