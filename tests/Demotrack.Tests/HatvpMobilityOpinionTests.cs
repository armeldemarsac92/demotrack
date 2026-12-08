using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpMobilityOpinionTests
{
    private static readonly DateOnly OpinionOn = new(2026, 9, 22);
    private const string Number = "2026-A-203";

    [Fact]
    public void PublishesOnlyFormerPublicOfficesWithTheirOwnEvidence()
    {
        const string page = """
            1 Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Madame Jeanne Durand
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des solidarités a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, collaboratrice parlementaire à l’Assemblée nationale de février 2021 à septembre 2024.
            Auparavant, l’intéressée a occupé, du 1er avril au 23 août 2020, le poste de conseillère spéciale
            chargée des relations avec les élus au sein du cabinet de Monsieur Louis Martin,
            alors ministre délégué auprès du ministre des solidarités, chargé de la santé (JORFARTI000000000001 et JORFTEXT000000000002).
            2. L’intéressée souhaite occuper le poste de cheffe de cabinet de la présidente d’une association.
            I. La saisine
            """;
        var opinion = CatalogueOpinion();
        Assert.True(HatvpMobilityOpinionObservations.IsCandidate(opinion));
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        Assert.Equal(opinion.Evidence.ExternalId, snapshot.PublicationScope);
        Assert.Equal(opinion.ReferenceUrl, snapshot.Document.Url);
        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(("Jeanne", "Durand"), (person.GivenName, person.FamilyName));
        Assert.Collection(snapshot.Observations.OfType<PositionObservation>(), parliament =>
        {
            Assert.Equal("parliamentary_collaboration", parliament.PositionKind);
            Assert.Equal((new DateOnly(2021, 2, 1), "month", "février 2021"),
                (parliament.EffectiveFrom, parliament.EffectiveFromPrecision, parliament.EffectiveFromRaw));
            Assert.Empty(parliament.Evidence.References);
        }, cabinet =>
        {
            Assert.Equal("ministerial_cabinet", cabinet.PositionKind);
            Assert.Equal((new DateOnly(2020, 4, 1), "day", "1er avril"),
                (cabinet.EffectiveFrom, cabinet.EffectiveFromPrecision, cabinet.EffectiveFromRaw));
            Assert.Equal("Page 1, paragraphe 1, phrase 2", cabinet.Evidence.Locator);
            Assert.Equal(["https://www.legifrance.gouv.fr/jorf/id/JORFARTI000000000001",
                "https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000000002"], cabinet.Evidence.References);
            Assert.Contains(new ObservationWithdrawalKey("document", opinion.ReferenceUrl), cabinet.Evidence.WithdrawalKeys!);
            Assert.Contains(new ObservationWithdrawalKey("document", opinion.Evidence.ExternalId), cabinet.Evidence.WithdrawalKeys!);
        });
    }

    [Theory]
    [InlineData("Résumé de l’avis n° 2026-203", "Madame X", "ancienne directrice du cabinet du ministre")]
    [InlineData("Avis n° 2026-204", "Madame Jeanne Durand", "ancienne directrice du cabinet du ministre")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "qui souhaite occuper le poste de cheffe du cabinet du ministre")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "qui a assisté Monsieur Louis Martin, conseiller puis directeur du cabinet du ministre de janvier 2019 à mars 2020")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "ancienne directrice des relations avec le cabinet du ministre")]
    public void RequiresNamedSubjectAndExplicitFormerOffice(string header, string person, string role)
    {
        var page = $"""
            1 {header} du 22 septembre 2026 relatif à la mobilité professionnelle de {person}
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des solidarités a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de {person}, {role}.
            2. Cette activité est envisagée.
            """;
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Fact]
    public void RequiresTheNamedSubjectAgainInASeparateClause()
    {
        const string page = """
            1 Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
            LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
            Rend l’avis suivant :
            1. Le ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, directrice-adjointe du cabinet de la secrétaire d’État chargée de la citoyenneté
            du 16 août 2022 au 31 mai 2023, puis Monsieur Louis Martin a occupé le poste de directeur du cabinet du ministre
            de juin 2023 à août 2024. Auparavant, du 1er février 2019 au 17 janvier 2021, Madame Durand occupait
            les fonctions de chargée de mission au sein du ministère de l’intérieur.
            2. Cette activité est envisagée.
            """;
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Collection(subject.Offices, cabinet =>
        {
            Assert.Equal("ministerial_cabinet", cabinet.Kind);
            Assert.Equal("Page 1, paragraphe 1, phrase 1, proposition 1", cabinet.Locator);
        }, administration =>
        {
            Assert.Equal("administrative_assignment", administration.Kind);
            Assert.Equal("Page 1, paragraphe 1, phrase 2", administration.Locator);
        });
    }

    [Fact]
    public void KeepsTheOfficeIdentityAcrossRawTextChangesAndRetainsTheLegacyWithdrawal()
    {
        var opinion = CatalogueOpinion();
        const string title = "Conseillère du cabinet du ministre";
        var office = new HatvpFormerOffice(title, "cabinet du ministre", "ministerial_cabinet", "Page 1",
            new HatvpOfficeDate(new DateOnly(2020, 4, 1), "day", "1er avril"),
            new HatvpOfficeDate(new DateOnly(2020, 8, 23), "day", "23 août 2020"), []);
        var edition = new HatvpMobilityOpinion("same-pdf", DateTimeOffset.UtcNow, new("Jeanne", "Durand", [office]));
        var first = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, edition);
        var updatedOffice = office with
        {
            Title = "conseillere du cabinet du ministre",
            StartsOn = office.StartsOn! with { Raw = "1 avril 2020" }
        };
        var second = HatvpMobilityOpinionObservations.BuildSnapshot(opinion with { OpinionOn = OpinionOn.AddDays(1) },
            edition with { Subject = edition.Subject! with { Offices = [updatedOffice] } });

        var firstPosition = Assert.Single(first.Observations.OfType<PositionObservation>());
        var secondPosition = Assert.Single(second.Observations.OfType<PositionObservation>());
        Assert.Equal(firstPosition.Evidence.ExternalId, secondPosition.Evidence.ExternalId);
        var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{title}|1er avril|23 août 2020")));
        var legacyKey = $"{first.Document.ExternalId}:office:{legacyHash}";
        Assert.NotEqual(legacyKey, firstPosition.Evidence.ExternalId);
        Assert.Contains(new ObservationWithdrawalKey("observation", legacyKey), firstPosition.Evidence.WithdrawalKeys!);
        Assert.Equal("rules:3:2026-09-22", first.Document.Version);
        Assert.Equal("rules:3:2026-09-23", second.Document.Version);
        Assert.Equal(first.Document.Sha256, second.Document.Sha256);
    }

    private static EthicsOpinionObservation CatalogueOpinion()
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/12/avis.pdf";
        var referenceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        var catalogue = new ObservationDocument("catalogue", "1", "HATVP", "Catalogue", EthicsConnector.CatalogueUrl,
            "Conditions HATVP", DateTimeOffset.UtcNow, null, "catalogue-sha256");
        return new EthicsOpinionObservation(new ObservationEvidence($"ethics:{Number}:{referenceHash}", "Tableau",
            "official_record", OpinionOn, [url], Document: catalogue), Number, OpinionOn,
            "Reconversion professionnelle (agent)", null, url);
    }
}
