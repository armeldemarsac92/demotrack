using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssociationAccountObservations(IHttpClientFactory clients, TimeProvider clock, IConfiguration configuration)
    : IFilingReader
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
        if (references.Select(deposit => deposit.Id).Distinct(StringComparer.Ordinal).Count() != references.Length)
            throw new InvalidDataException("La sélection contient deux fois le même dépôt de comptes.");
        return references;
    }

    internal static string RequestUrl(AssociationAccountReference reference)
    {
        var filter = Uri.EscapeDataString($"id = '{reference.Id}'");
        return $"{AssociationAccountDeposit.DilaRecords}?where={filter}&select={AssociationAccountDeposit.Fields}&limit=2";
    }

    public async Task<IReadOnlyList<OrganizationFiling>> ReadAsync(CancellationToken token)
    {
        var selection = Selection(configuration);
        using var client = clients.CreateClient(Source);
        var readings = new List<OrganizationFiling>(selection.Length);
        foreach (var reference in selection)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync(RequestUrl(reference), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            PublicationRateLimitedException.ThrowIfLimited(response, clock);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            readings.Add(ReadJson(bytes, reference, clock.GetUtcNow()));
        }
        if (readings.Select(item => item.Observation.Evidence.References.Single())
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() != readings.Count)
            throw new InvalidDataException("Plusieurs dépôts citent le même avis de publication.");
        return readings;
    }

    internal static OrganizationFiling ReadJson(byte[] bytes, AssociationAccountReference reference,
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

    internal static int NativeRevision(string version)
    {
        var separator = version.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(version.AsSpan(separator + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var revision))
            throw new InvalidDataException("La version historique du dépôt de comptes est illisible.");
        return revision;
    }
}
