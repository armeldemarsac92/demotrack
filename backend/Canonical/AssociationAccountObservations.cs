using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record AssociationAccountReading(ObservationDocument Document, OrganizationObservation Observation, int Revision);

internal sealed class AssociationAccountObservations(IHttpClientFactory clients, TimeProvider clock, IConfiguration configuration)
{
    public const string Source = "jo-associations";
    public const string MappingVersion = "account-deposits-v1";
    public const string DepositsKey = "AssociationAccounts:Deposits";
    private const int MaximumDeposits = 100;
    private const int MaxResponseBytes = 1024 * 1024;

    internal static AssociationAccountReference[] Selection(IConfiguration config)
    {
        var deposits = config.GetSection(DepositsKey).GetChildren()
            .Select(item => AssociationAccountReference.Parse(item.Value)).ToArray();
        if (deposits.Length is 0 or > MaximumDeposits || deposits.Any(deposit => deposit is null))
            throw new InvalidDataException("Configurer de 1 à 100 références de dépôts de comptes au format SIREN_jjMMyyyy.");

        var references = deposits.OfType<AssociationAccountReference>().OrderBy(deposit => deposit.Id, StringComparer.Ordinal).ToArray();
        if (references.Select(deposit => deposit.Siren).Distinct(StringComparer.Ordinal).Count() != references.Length)
            throw new InvalidDataException("La sélection exige un seul dépôt de comptes par SIREN.");
        return references;
    }

    internal static string RequestUrl(AssociationAccountReference reference)
    {
        var filter = Uri.EscapeDataString($"id = '{reference.Id}'");
        return $"{AssociationAccountDeposit.DilaRecords}?where={filter}&select={AssociationAccountDeposit.Fields}&limit=2";
    }

    public async Task<SnapshotResult> ImportAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        var selection = Selection(configuration);
        using var client = clients.CreateClient(Source);
        var readings = new List<AssociationAccountReading>(selection.Length);
        foreach (var reference in selection)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync(RequestUrl(reference), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            readings.Add(ReadJson(bytes, reference, clock.GetUtcNow()));
        }
        return await AcceptAsync(dataSource, readings, token);
    }

    internal static AssociationAccountReading ReadJson(byte[] bytes, AssociationAccountReference reference,
        DateTimeOffset collectedAt)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            var records = root.GetProperty("records");
            if (root.GetProperty("total_count").GetInt32() != 1 || records.GetArrayLength() != 1)
                throw new InvalidDataException("La réponse des dépôts de comptes ne couvre pas exactement la sélection.");

            var account = AssociationAccountDeposit.Read(records[0].GetProperty("record"));
            if (account is null || account.Reference != reference)
                throw new InvalidDataException("Un dépôt de comptes est invalide, non sélectionné ou ambigu.");

            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var publicKey = $"{Source}:{hash}";
            var url = RequestUrl(reference);
            var aliases = new[] { reference.Id, account.Url, url, publicKey, hash };
            var document = new ObservationDocument(reference.Id, FormattableString.Invariant($"{MappingVersion}:{account.Revision}"),
                AssociationAccountDeposit.Producer, "Dépôt des comptes d’une association", url, "Licence Ouverte",
                collectedAt, account.PublishedOn, hash)
            { PublicKey = publicKey, WithdrawalAliases = aliases };
            var locator = FormattableString.Invariant(
                $"$.records[0].record.fields · clôture {reference.ClosingDate:yyyy-MM-dd} · version {account.Revision}");
            var evidence = new ObservationEvidence($"{Source}:deposit:{reference.Id}", locator, "official_record", account.PublishedOn,
                [account.Url], SourceRecordId: reference.Id, WithdrawalAliases: [reference.Id, account.RecordId],
                DocumentAliases: aliases, CarryWithdrawal: reference.Id);
            var observation = new OrganizationObservation(evidence, $"{Source}:declarant:{reference.Siren}",
                account.Title, "legal_unit", "unknown", null, [],
                [$"siren:{reference.Siren}"], SirenEvidence: SirenEvidence.Attestation)
            { IdentifierOrigin = new("declarant:siren:" + reference.Siren, reference.Id, IsOriginal: true) };
            return new(document, observation, account.Revision);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("La réponse des dépôts de comptes est illisible ou mal formée.", error);
        }
    }

    private static int NativeRevision(string version)
    {
        var separator = version.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(version.AsSpan(separator + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var revision))
            throw new InvalidDataException("La version historique du dépôt de comptes est illisible.");
        return revision;
    }

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource,
        IReadOnlyList<AssociationAccountReading> readings, CancellationToken token)
    {
        if (readings.Count == 0 || readings.Select(item => item.Observation.Evidence.References.Single())
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != readings.Count)
            throw new InvalidDataException("La sélection de dépôts de comptes est vide ou ambiguë.");

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, Source, token);

        // The native correction belongs to the deposit, not the current selection
        // or the time we happened to collect it. Include previously omitted deposits.
        var history = (await db.QueryAsync<(string ExternalId, string Version, string Sha256)>(Command("""
            SELECT external_id, version, sha256 FROM ingestion.document
            WHERE source = @Source AND external_id = ANY(@ids)
            """, new { Source, ids = readings.Select(item => item.Document.ExternalId).ToArray() })))
            .ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        foreach (var item in readings)
        {
            var previous = history[item.Document.ExternalId].Select(former =>
                (Revision: NativeRevision(former.Version), former.Sha256))
                .OrderByDescending(former => former.Revision).FirstOrDefault();
            if (previous.Sha256 is null)
                continue;
            if (item.Revision < previous.Revision)
                return new(null, revision, "preserved-current-edition", 0);
            if (item.Revision == previous.Revision && item.Document.Sha256 != previous.Sha256)
                throw new InvalidDataException("Deux lectures du même rectificatif portent des contenus différents.");
        }

        var documents = readings.ToDictionary(item => item.Observation.Evidence.ExternalId, item => item.Document,
            StringComparer.Ordinal);

        // The batch is a complete explicit selection, not a document cited by its observations.
        // Its digest identifies a deterministic collection of individually verifiable documents.
        var manifest = string.Join("\n", readings.OrderBy(item => item.Document.ExternalId, StringComparer.Ordinal)
            .Select(item => $"{item.Document.ExternalId}:{item.Document.Sha256}"));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest)));
        var receipt = new ObservationDocument("jo_associations", MappingVersion, AssociationAccountDeposit.Producer,
            "Sélection de dépôts de comptes des associations", $"urn:demotrack:association-accounts:{hash}", "Licence Ouverte",
            readings.Max(item => item.Document.CollectedAt), null, hash);
        var snapshot = new ObservationSnapshot(Source, receipt, readings.Select(item => (Observation)item.Observation).ToArray(),
            readings.Count, 0, new Dictionary<string, int>())
        { TrackDocumentCorrections = true };
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, "", revision, token, proofs: documents);
        if (result.Outcome == "unchanged")
            await db.ExecuteAsync(Command("""
                UPDATE ingestion.batch SET last_confirmed_at = @CollectedAt
                WHERE id = @BatchId AND greatest(accepted_at, last_confirmed_at) < @CollectedAt
                """, new { result.BatchId, CollectedAt = receipt.CollectedAt.ToUniversalTime() }));
        if (result.Outcome is "accepted" or "unchanged")
            await tx.CommitAsync(token);
        return result;
    }
}
