using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class BodaccAccountObservations(IHttpClientFactory clients, TimeProvider clock, IConfiguration configuration)
    : IFilingReader
{
    public const string Source = "bodacc-comptes";
    public const string MappingVersion = "account-deposits-v1";
    public const string DepositsKey = "BodaccAccounts:Deposits";
    private const int MaximumDeposits = 100;
    private const int MaximumCorrections = 8;
    private const int PageSize = 100;
    private const int MaximumCandidates = 1000;
    private const int MaxResponseBytes = 1024 * 1024;

    internal static BodaccDepositReference[] Selection(IConfiguration config)
    {
        var deposits = config.GetSection(DepositsKey).GetChildren()
            .Select(item => BodaccDepositReference.Parse(item.Value)).ToArray();
        if (deposits.Length is 0 or > MaximumDeposits || deposits.Any(deposit => deposit is null))
            throw new InvalidDataException("Configurer de 1 à 100 références initiales de dépôts BODACC C.");

        var references = deposits.OfType<BodaccDepositReference>().OrderBy(deposit => deposit.Id, StringComparer.Ordinal).ToArray();
        if (references.Select(reference => reference.Id).Distinct(StringComparer.Ordinal).Count() != references.Length)
            throw new InvalidDataException("Chaque avis initial doit être sélectionné une seule fois.");
        return references;
    }

    internal static string RequestUrl(BodaccDepositReference reference) =>
        RecordsUrl($"id = '{reference.Id}'", BodaccAccountDeposit.Fields, 2);

    private static string RecordsUrl(string filter, string fields, int limit) =>
        FormattableString.Invariant($"{BodaccAccountDeposit.Records}?where={Uri.EscapeDataString(filter)}&select={fields}&limit={limit}");

    public IReadOnlyList<string> SelectedKeys => Selection(configuration).Select(item => item.Id).ToArray();

    public async Task<IReadOnlyList<OrganizationFiling>> ReadAsync(string key, CancellationToken token)
    {
        var reference = BodaccDepositReference.Parse(key) ?? throw new InvalidDataException("Référence de dépôt invalide.");
        using var client = clients.CreateClient(Source);
        var readings = new List<OrganizationFiling>();
        var bytes = await FetchAsync(client, RequestUrl(reference), token);
        var current = ReadJson(bytes, reference, clock.GetUtcNow());
        var tip = reference;
        for (var corrections = 0; ; corrections++)
        {
            readings.Add(current);
            if (current.Revoked)
                break;
            var next = await FindSuccessorAsync(client, tip, token);
            if (next is null)
                break;
            if (corrections == MaximumCorrections)
                throw new InvalidDataException("La chaîne de corrections BODACC dépasse la limite de lecture.");

            tip = next.Reference;
            bytes = await FetchAsync(client, RequestUrl(tip), token);
            current = ReadJson(bytes, reference, clock.GetUtcNow(), current, next);
        }
        return readings;
    }

    internal static OrganizationFiling ReadJson(byte[] bytes, BodaccDepositReference initial, DateTimeOffset collectedAt,
        OrganizationFiling? previous = null, BodaccDepositNotice? expected = null)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes, BodaccAccountDeposit.SourceJson);
            var root = json.RootElement;
            var results = root.GetProperty("results");
            if (root.GetProperty("total_count").GetInt32() != 1 || results.GetArrayLength() != 1)
                throw new InvalidDataException("La réponse du BODACC ne couvre pas exactement l’avis demandé.");

            var account = BodaccAccountDeposit.Read(results[0]);
            var notice = account.Notice;
            var reference = notice.Reference;
            if (notice.PublishedOn > DateOnly.FromDateTime(collectedAt.UtcDateTime) ||
                expected is not null && notice != expected)
                throw new InvalidDataException("La lecture de l’avis BODACC ne concorde pas avec sa publication.");

            if (previous is null)
            {
                if (reference != initial || notice.Type != "annonce")
                    throw new InvalidDataException("La sélection doit désigner un avis initial de dépôt.");
            }
            else
            {
                var predecessor = BodaccDepositReference.Parse(previous.Observation.Evidence.SourceRecordId);
                if (previous.Revoked || previous.Document.ExternalId != initial.Id ||
                    predecessor is null || notice.Previous is not { } link || !link.RefersTo(predecessor) ||
                    previous.Document.PublishedOn is not { } published || !link.HasDate(published) ||
                    notice.PublishedOn < published || reference.Revision <= previous.Revision ||
                    !previous.Observation.RegistryIdentifiers.SequenceEqual([$"siren:{account.Siren}"]))
                    throw new InvalidDataException("La correction BODACC ne prolonge pas un dépôt identifié sans ambiguïté.");
            }

            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var publicKey = $"{Source}:{hash}";
            var url = RequestUrl(reference);
            var officialUrl = BodaccAccountDeposit.NoticeUrl(reference.Id);
            var aliases = new[] { initial.Id, reference.Id, officialUrl, url, publicKey, hash }
                .Concat(previous?.Document.WithdrawalAliases ?? []).Distinct(StringComparer.Ordinal).ToArray();
            var document = new ObservationDocument(initial.Id, FormattableString.Invariant($"{MappingVersion}:{reference.Revision}"),
                BodaccAccountDeposit.Producer,
                notice.Type == "annulation" ? "Annulation d’un avis de dépôt de comptes" : "Avis de dépôt de comptes BODACC C",
                url, "Licence Ouverte", collectedAt, notice.PublishedOn, hash)
            { PublicKey = publicKey, WithdrawalAliases = aliases };

            if (notice.Type == "annulation")
                return new OrganizationFiling(document, previous!.Observation, reference.Revision) { Revoked = true };

            var locator = FormattableString.Invariant(
                $"$.results[0] · avis {reference.Id} · listepersonnes.personne.numeroImmatriculation.numeroIdentification, registre · depot.dateCloture {account.ClosingDate:yyyy-MM-dd} · dateparution {notice.PublishedOn:yyyy-MM-dd}");
            if (notice.Previous is not null)
                locator += $" · parutionavisprecedent : {previous!.Observation.Evidence.SourceRecordId}";
            var evidence = new ObservationEvidence($"{Source}:deposit:{initial.Id}", locator, "official_record",
                notice.PublishedOn, [officialUrl], SourceRecordId: reference.Id, WithdrawalAliases: [initial.Id, reference.Id],
                DocumentAliases: aliases, CarryWithdrawal: initial.Id);
            var observation = new OrganizationObservation(evidence, $"{Source}:declarant:{account.Siren}",
                account.Name, "legal_unit", "unknown", null, [], [$"siren:{account.Siren}"], SirenEvidence: SirenEvidence.Attestation)
            { IdentifierOrigin = new($"declarant:siren:{account.Siren}", reference.Id, IsOriginal: true) };
            return new(document, observation, reference.Revision)
            {
                UniqueNotice = officialUrl,
                Closure = new(account.ClosingDate!.Value, "day", account.ClosingRaw!, "$.results[0].depot.dateCloture"),
                DepositType = account.DepositType
            };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or ArgumentException)
        {
            throw new InvalidDataException("La réponse BODACC est illisible ou mal formée.", error);
        }
    }

    private async Task<BodaccDepositNotice?> FindSuccessorAsync(HttpClient client, BodaccDepositReference reference,
        CancellationToken token)
    {
        var filter = $"typeavis in ('annulation','rectificatif') and search(parutionavisprecedent,'{reference.Issue}')";
        var baseUrl = RecordsUrl(filter, BodaccAccountDeposit.NoticeFields, PageSize) + "&order_by=id";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        BodaccDepositNotice? successor = null;
        int? total = null;
        try
        {
            for (var offset = 0; total is null || offset < total.Value; offset += PageSize)
            {
                var bytes = await FetchAsync(client, baseUrl + "&offset=" + offset.ToString(CultureInfo.InvariantCulture), token);
                using var json = JsonDocument.Parse(bytes, BodaccAccountDeposit.SourceJson);
                var count = json.RootElement.GetProperty("total_count").GetInt32();
                var results = json.RootElement.GetProperty("results");
                total ??= count;
                if (count != total || count < 0 || count > MaximumCandidates ||
                    results.GetArrayLength() != Math.Min(PageSize, count - offset))
                    throw new InvalidDataException("La recherche des corrections BODACC est incomplète.");

                foreach (var result in results.EnumerateArray())
                {
                    var id = result.GetProperty("id").GetString();
                    var previous = BodaccDepositNotice.ReadPrevious(result);
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id) || previous is null)
                        throw new InvalidDataException("La recherche des corrections BODACC est ambiguë.");
                    if (!previous.RefersTo(reference))
                        continue;
                    if (successor is not null)
                        throw new InvalidDataException("Plusieurs corrections désignent le même avis de dépôt.");
                    successor = BodaccDepositNotice.Read(result);
                }
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or ArgumentException)
        {
            throw new InvalidDataException("Les références de corrections BODACC sont illisibles.", error);
        }
        return successor;
    }

    private async Task<byte[]> FetchAsync(HttpClient client, string requestUrl, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var url = new Uri(requestUrl);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        PublicationRateLimitedException.ThrowIfLimited(response, clock);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("Le BODACC n’a pas fourni le document JSON demandé.");

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }
}
