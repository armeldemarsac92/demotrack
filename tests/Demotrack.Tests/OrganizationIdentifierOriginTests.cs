using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class OrganizationIdentifierOriginTests
{
    private const string Siren = "123456782";
    private static readonly AttestationOrigin Register = new("insee:sirene", Siren, true);
    private static readonly AttestationOrigin Declaration = new("declaration", "form-37", true);

    [Fact]
    public void LaRechercheRespecteLEtablissementIndiqueEtEcarteLesReferencesContradictoires()
    {
        const string siret = "73282932000074";
        string[] compatible = ["siren:732829320", "siret:" + siret];
        Assert.Equal(siret, OrganizationIdentifiers.LookupNumber("administrative_service", compatible, null));
        Assert.Equal("732829320", OrganizationIdentifiers.LookupNumber("legal_unit", compatible, null));
        Assert.Null(OrganizationIdentifiers.LookupNumber("administrative_service", ["siren:552100554", "siret:" + siret], null));
        Assert.Null(OrganizationIdentifiers.LookupNumber("administrative_service", compatible, true));
    }

    [Fact]
    public void LaFiliationEtLesPiecesConditionnentLaConfirmationDIdentite()
    {
        var anchor = new RegisterIdentities.Witness(Guid.NewGuid(), 1, "insee:sirene", Siren, true, Siren,
            "digest-a", "legal_unit", RegisterIdentities.LegalUnit, "Éditeur commun", "https://example.test/a")
        { Origin = Register };
        var peer = anchor with
        {
            EntityId = Guid.NewGuid(),
            ObservationId = 2,
            IsPrimary = false,
            DocumentSha256 = "digest-b",
            Url = "https://example.test/b",
            Origin = Declaration
        };
        Assert.True(anchor.CanCompare(peer));
        Assert.False(anchor.CanCompare(peer with { Origin = Declaration with { IsOriginal = false } }));
        Assert.False(anchor.CanCompare(peer with { Origin = Register with { Reference = "copie" }, Producer = "Nouvel éditeur" }));
        Assert.False(anchor.CanCompare(peer with { Origin = null, Producer = "Nouvel éditeur" }));
        Assert.False(anchor.CanCompare(peer with { DocumentSha256 = anchor.DocumentSha256 }));
        Assert.False(anchor.CanCompare(peer with { Url = anchor.Url }));

        var council = anchor with { Method = RegisterIdentities.Council };
        var transcription = peer with { Method = RegisterIdentities.Council };
        Assert.True(council.CanCompare(transcription));
        Assert.False(council.CanCompare(transcription with { Origin = Register, Producer = "Autre éditeur" }));
        Assert.False(council.CanCompare(transcription with { Origin = null }));

        var biography = peer with
        {
            Origin = null,
            SupportingAttestations = [new([Declaration], [("digest-c", "https://example.test/c")])]
        };
        Assert.True(anchor.CanCompare(biography));
        Assert.False(anchor.CanCompare(biography with
        {
            SupportingAttestations = [new([Register], [("digest-c", "https://example.test/c")])]
        }));
        Assert.False(anchor.CanCompare(biography with
        {
            SupportingAttestations = [new([Declaration], [(anchor.DocumentSha256, "https://example.test/c")])]
        }));
    }

    [Fact]
    public void LaFiliationDuRattachementDeServiceEstDistincteDeLaDeclarationDIdentite()
    {
        var unit = new LegalUnitProjection.Unit(Guid.NewGuid(), 1, Siren, "digest-a", "https://example.test/a") { Origin = Register };
        var service = new LegalUnitProjection.Service(Guid.NewGuid(), 2, Siren, "digest-b", "https://example.test/b",
            "directory", "office-37")
        { Origin = new("annuaire", "office-37", true) };
        Assert.True(service.IndependentOf(unit));
        Assert.False((service with { Origin = Register }).IndependentOf(unit));
        Assert.False((service with { Origin = service.Origin! with { IsOriginal = false } }).IndependentOf(unit));
        Assert.False((service with { Origin = null }).IndependentOf(unit));
        Assert.False((service with { Sha256 = unit.Sha256 }).IndependentOf(unit));
        Assert.False((service with { Url = unit.Url }).IndependentOf(unit));
    }

    [Fact]
    public void LesAdaptateursRelisentLesAttestationsNativesSansInventerDOrigine()
    {
        var key = "entreprises:siren:" + Siren;
        var register = new RecordedOrganizationIdentifier
        {
            ObservationId = 1,
            OrganizationKind = "legal_unit",
            AssertionKind = "official_record",
            RegistryIdentifiers = ["siren:" + Siren],
            RegistryAuthority = false,
            InvalidSiret = null,
            Evidence = null,
            Scope = Siren,
            RegisterSiren = Siren,
            RegisterOutcome = "checked",
            Source = "entreprises",
            Entity = key,
            ExternalId = key,
            SourceRecordId = key,
            Locator = "$.results[0]",
            Url = "https://recherche-entreprises.api.gouv.fr/search?q=" + Siren,
            DocumentKey = "annuaire:siren:" + Siren,
            DocumentVersion = "2026-01-01"
        };
        Assert.Equal(new RecoveredOrganizationIdentifier(Register, SirenEvidence.Register), SourceCatalog.RestoreIdentifierOrigin(register));
        Assert.Null(SourceCatalog.RestoreIdentifierOrigin(register with { Source = "copie" }));
        Assert.Null(SourceCatalog.RestoreIdentifierOrigin(register with { RegisterOutcome = "restricted" }));

        var office = "ec4ea713-5596-484e-9770-187186bcdbfe";
        var service = register with
        {
            Source = "dila",
            OrganizationKind = "administrative_service",
            Scope = "",
            RegisterSiren = null,
            RegisterOutcome = null,
            Entity = "dila:org:" + office,
            ExternalId = "dila:org:" + office,
            SourceRecordId = "dila:org:" + office,
            Url = DilaConnector.ExportUrl,
            Locator = $"/service/0 (id {office})"
        };
        Assert.Equal(new AttestationOrigin("dila:annuaire", service.Entity, true), SourceCatalog.RestoreIdentifierOrigin(service)?.Origin);
        Assert.Null(SourceCatalog.RestoreIdentifierOrigin(service with { InvalidSiret = true }));
        var declarant = LobbyingConnector.OrganizationId("SIREN", Siren);
        var declaration = service with
        {
            Source = "lobbying",
            OrganizationKind = "registered_interest_organization",
            AssertionKind = "declaration",
            Entity = declarant,
            ExternalId = declarant,
            SourceRecordId = declarant,
            Url = LobbyingConnector.ExportUrl,
            Locator = "$.publications[9]"
        };
        Assert.Equal(new AttestationOrigin("declarant:siren:" + Siren, declarant, true), SourceCatalog.RestoreIdentifierOrigin(declaration)?.Origin);
        Assert.Null(SourceCatalog.RestoreIdentifierOrigin(declaration with { Locator = "copie du registre" }));
    }
}
