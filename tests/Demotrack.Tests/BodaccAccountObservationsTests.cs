using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class BodaccAccountObservationsTests
{
    private const string First = "C20250054524";
    private const string Second = "C20260047883";
    private const string CorrectedInitial = "C202600478734";
    private const string Correction = "C2026006411870";
    private const string CancelledInitial = "C202600477011";
    private const string Cancellation = "C202600816914";
    private static readonly DateTimeOffset CollectedAt = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    private static string Response(string id, string published, string? closing, string type = "annonce",
        string? preceding = null, string? precedingDate = null, string personType = "pm", string siren = "000000018",
        string? registry = null)
    {
        var reference = BodaccDepositReference.Parse(id)!;
        var previous = BodaccDepositReference.Parse(preceding);
        return JsonSerializer.Serialize(new
        {
            total_count = 1,
            results = new[]
            {
                new
                {
                    id, publicationavis = "C", parution = reference.Issue, numeroannonce = reference.Number,
                    dateparution = published, typeavis = type, familleavis = "dpc",
                    registre = new[] { registry ?? siren },
                    listepersonnes = JsonSerializer.Serialize(new
                    {
                        personne = new
                        {
                            typePersonne = personType,
                            numeroImmatriculation = new { numeroIdentification = siren.Insert(6, " ").Insert(3, " "), codeRCS = "RCS" },
                            denomination = "Société fictive des Nuages",
                            adresseSiegeSocial = new { nomVoie = "ADRESSE-DE-TEST" },
                            administration = "NOM-PHYSIQUE-DE-TEST"
                        }
                    }),
                    depot = closing is null ? null : JsonSerializer.Serialize(new { dateCloture = closing, typeDepot = "Comptes annuels et rapports" }),
                    parutionavisprecedent = previous is null ? null : JsonSerializer.Serialize(new
                    {
                        nomPublication = "BODACC C", numeroParution = previous.Issue,
                        numeroAnnonce = previous.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), dateParution = precedingDate
                    })
                }
            }
        });
    }

    private static OrganizationFiling Read(string json, string initial, OrganizationFiling? previous = null) =>
        BodaccAccountObservations.ReadJson(Encoding.UTF8.GetBytes(json), BodaccDepositReference.Parse(initial)!, CollectedAt, previous);

    [Fact]
    public void SeparateInitialNoticesOfOneLegalEntityHaveSeparateDocumentProofs()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{BodaccAccountObservations.DepositsKey}:0"] = Second,
            [$"{BodaccAccountObservations.DepositsKey}:1"] = First
        }).Build();

        Assert.Equal([First, Second], BodaccAccountObservations.Selection(config).Select(reference => reference.Id));
        var json = Response(First, "2025-03-18", "2024-10-31");
        var first = Read(json, First);
        var second = Read(Response(Second, "2026-03-10", "2025-10-31"), Second);
        Assert.Equal(First, first.Document.ExternalId);
        Assert.Equal(Second, second.Document.ExternalId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))), first.Document.Sha256);
        Assert.Contains(Uri.EscapeDataString($"id = '{First}'"), first.Document.Url);
        Assert.Contains(Uri.EscapeDataString($"id = '{Second}'"), second.Document.Url);
        Assert.Equal("Licence Ouverte", first.Document.License);
        Assert.Equal(new DateOnly(2025, 3, 18), first.Document.PublishedOn);
        Assert.Equal(20250054000524L, first.Revision);
        Assert.Equal(first.Observation.SourceEntityId, second.Observation.SourceEntityId);
        Assert.NotEqual(first.Observation.Evidence.ExternalId, second.Observation.Evidence.ExternalId);
        Assert.Equal("legal_unit", first.Observation.OrganizationKind);
        Assert.Equal(["siren:000000018"], first.Observation.RegistryIdentifiers);
        Assert.Equal(SirenEvidence.Attestation, first.Observation.SirenEvidence);
        Assert.Equal(new AttestationOrigin("declarant:siren:000000018", First, true), first.Observation.IdentifierOrigin);
        Assert.Equal([BodaccAccountDeposit.NoticeUrl(First)], first.Observation.Evidence.References);
        Assert.Contains("depot.dateCloture 2024-10-31", first.Observation.Evidence.Locator);
        Assert.Equal(First, first.Observation.Evidence.CarryWithdrawal);
        Assert.DoesNotContain("ADRESSE-DE-TEST", JsonSerializer.Serialize(first));
        Assert.DoesNotContain("NOM-PHYSIQUE-DE-TEST", JsonSerializer.Serialize(first));

        config[$"{BodaccAccountObservations.DepositsKey}:0"] = First;
        Assert.Throws<InvalidDataException>(() => BodaccAccountObservations.Selection(config));
    }

    [Fact]
    public void AnExplicitCorrectionMayCorrectTheClosingDateAndKeepsTheInitialDepositKey()
    {
        var initial = Read(Response(CorrectedInitial, "2026-03-10", "2025-12-31"), CorrectedInitial);
        var payload = Response(Correction, "2026-04-02", "2024-12-31", "rectificatif", CorrectedInitial, "2026-03-10");
        var corrected = Read(payload, CorrectedInitial, initial);

        Assert.Equal(initial.Document.ExternalId, corrected.Document.ExternalId);
        Assert.Equal(initial.Observation.Evidence.ExternalId, corrected.Observation.Evidence.ExternalId);
        Assert.True(corrected.Revision > initial.Revision);
        Assert.Equal(20260064011870L, corrected.Revision);
        Assert.Equal(Correction, corrected.Observation.Evidence.SourceRecordId);
        Assert.Contains("depot.dateCloture 2024-12-31", corrected.Observation.Evidence.Locator);
        Assert.Contains($"parutionavisprecedent : {CorrectedInitial}", corrected.Observation.Evidence.Locator);
        Assert.Contains(CorrectedInitial, corrected.Document.WithdrawalAliases);
        Assert.Contains(Correction, corrected.Document.WithdrawalAliases);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), corrected.Document.Sha256);
        Assert.Equal([BodaccAccountDeposit.NoticeUrl(Correction)], corrected.Observation.Evidence.References);

        Assert.Throws<InvalidDataException>(() => Read(payload, Correction));
        Assert.Throws<InvalidDataException>(() => Read(
            Response(Correction, "2026-04-02", "2024-12-31", "rectificatif", First, "2025-03-18"), CorrectedInitial, initial));
        Assert.Throws<InvalidDataException>(() => Read(
            Response(Correction, "2026-04-02", "2024-12-31", "rectificatif", CorrectedInitial, "2026-03-10", siren: "000000026"), CorrectedInitial, initial));
    }

    [Fact]
    public void LinkedCancellationProducesARevokedEditionWithTheAnnulmentProof()
    {
        var initial = Read(Response(CancelledInitial, "2026-03-10", "2025-10-31"), CancelledInitial);
        var payload = Response(Cancellation, "2026-04-28", null, "annulation", CancelledInitial, "2026-03-10");
        var cancelled = Read(payload, CancelledInitial, initial);
        Assert.True(cancelled.Revoked);
        Assert.Equal(initial.Observation, cancelled.Observation);
        Assert.Equal(CancelledInitial, cancelled.Document.ExternalId);
        Assert.Equal(new DateOnly(2026, 4, 28), cancelled.Document.PublishedOn);
        Assert.Equal(20260081006914L, cancelled.Revision);
        Assert.Contains(Cancellation, cancelled.Document.WithdrawalAliases);
        Assert.Contains(Uri.EscapeDataString($"id = '{Cancellation}'"), cancelled.Document.Url);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), cancelled.Document.Sha256);
    }

    [PostgreSqlFact]
    public Task AWithdrawnAnnulmentStillSupersedesItsPredecessor() => WithDatabase(async (dataSource, db) =>
    {
        const string source = BodaccAccountObservations.Source;
        var initial = Read(Response(CancelledInitial, "2026-03-10", "2025-10-31"), CancelledInitial);
        var annulment = Read(Response(Cancellation, "2026-04-28", null, "annulation", CancelledInitial, "2026-03-10"),
            CancelledInitial, initial);
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", Cancellation, default);

        var result = await HistoricalFilings.AcceptAsync(dataSource, source, [initial, annulment], default);
        var projection = new IdentityProjection(dataSource);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));
        Assert.Equal(initial.Document.Sha256, await db.QuerySingleAsync<string>("SELECT sha256 FROM ingestion.document"));
        Assert.Equal("preserved-current-edition",
            (await HistoricalFilings.AcceptAsync(dataSource, source, [initial], default)).Outcome);
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.direct_organization_siren"));
    });

    [Fact]
    public void NaturalPersonsAndInconsistentOrIncompleteRegistrationsDoNotProduceAttestations()
    {
        Assert.Throws<InvalidDataException>(() => Read(Response(First, "2025-03-18", "2024-10-31", personType: "pp"), First));
        Assert.Throws<InvalidDataException>(() => Read(Response(First, "2025-03-18", "2024-10-31", registry: "000000026"), First));
        Assert.Throws<InvalidDataException>(() => Read(Response(First, "2025-03-18", "2024-10-31", siren: "000000019"), First));
        Assert.Throws<InvalidDataException>(() => Read(Response(First, "2025-03-18", "2025-10-31"), First));
        Assert.Throws<InvalidDataException>(() => Read(Response(First, "2025-03-18", null), First));
    }
}
