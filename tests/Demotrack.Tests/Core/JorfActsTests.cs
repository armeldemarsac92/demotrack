using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfActsTests
{
    // Titres et lignes réels, pris dans des numéros de 1991 à 2025.
    [Theory]
    [InlineData("ARRETE", "Arrêté du 18 mai 1995 portant nomination à la présidence de la République", "M. le général d'armée Christian Quesnot est nommé chef de l'état-major particulier du Président de la République.")]
    [InlineData("ARRETE", "Arrêté du 6 mai 1991 portant affectation de conseillers de chambre régionale des comptes", "M. Hepp (André), Midi-Pyrénées.")]
    [InlineData("DECRET", "Décret du 23 août 2012 portant nomination et titularisation de conservateurs du patrimoine", "Marion Audoly.")]
    [InlineData("DECRET", "Décret du 27 juillet 2020 portant maintien en détachement (magistrature)", "M. BOUDY (Jacques), magistrat du premier grade, est maintenu en position de détachement auprès de la grande chancellerie de la Légion d'honneur")]
    [InlineData("ARRETE", "Arrêté du 20 juillet 2012 portant nomination du directeur régional de l'environnement, de l'aménagement et du logement de la Corse (rectificatif)", "Au lieu de : « M. Patrick BARRUOL », lire : « M. Patrice BARRUOL ».")]
    [InlineData("ARRETE", "Arrêté du 19 avril 1995 relatif aux formalités administratives", "M. Richard (Jacky), directeur des personnels administratifs, ouvriers et de service, est chargé de développer les actions du ministère")]
    [InlineData("ARRETE", "Arrêté du 6 mars 2003 portant nomination (police nationale)", "le commissaire divisionnaire Christian Mittaux, directeur départemental de la sécurité publique du Nord à Lille, est nommé contrôleur général")]
    [InlineData("ARRETE", "Arrêté du 19 avril 2004 portant nomination au cabinet du secrétaire d'Etat", "Directeur du cabinet : Jean-Marc Aubert, administrateur de l'Institut national de la statistique et des études économiques ;")]
    [InlineData("DECRET", "Décret du 5 juillet 1994 portant nomination au conseil de l'ordre des Palmes académiques", "M. Francis Delon, directeur des affaires générales, est nommé membre du conseil de l'ordre des Palmes académiques")]
    [InlineData("ARRETE", "Arrêté du 17 février 2017 portant cessation de fonctions au cabinet du ministre", "les mots : « à compter du 1er mars 2017 » sont remplacés par les mots : « à compter du 27 février 2017 ».")]
    [InlineData("ARRETE", "Arrêté du 22 décembre 2000 portant nomination à la commission chargée de rendre un avis motivé sur les demandes de reconnaissance de qualification à l'exercice de la profession de géomètre expert", "M. André Radier, président du Conseil supérieur de l'ordre des géomètres experts.")]
    [InlineData("DECRET", "Décret du 24 août 2006 portant nomination du président et du secrétaire de la Commission nationale de la médaille de la Résistance française", "M. Pierre Messmer, chancelier de l'ordre de la Libération, est nommé président de la Commission nationale")]
    public void AnArticleThatNamesSomeoneIsKept(string nature, string title, string line) =>
        Assert.True(JorfActs.NamesSomeone(nature, title, [line]));

    [Theory]
    [InlineData("ARRETE", "Arrêté du 11 mars 2008 portant nomination d'une notaire (officiers publics ou ministériels)", "Mme Martin (Anne) est nommée notaire à la résidence de Lyon.")]
    [InlineData("DECRET", "Décret du 14 juillet 2020 portant promotion dans l'ordre national de la Légion d'honneur", "M. Martin (Jean), directeur d'hôpital.")]
    [InlineData("DECRET", "Décret du 12 septembre 2022 portant naturalisation", "Mme Martin (Anne)")]
    [InlineData("DECISION", "Décision du 14 mars 2008 portant délégation de signature", "Délégation est donnée à M. Jean Martin, chargé de la sous-direction.")]
    [InlineData("DECRET", "Décret n° 2008-264 du 17 mars 2008 relatif aux conditions de nomination", "Le directeur est nommé par arrêté du ministre.")]
    [InlineData("ARRETE", "Arrêté du 30 mai 2005 portant nomination au conseil d'administration du Parc national", "Le présent arrêté sera publié au Journal officiel de la République française.")]
    // Une succession sans héritier, que la source range sous le titre d'un autre arrêté ; un gel d'avoirs.
    [InlineData("ARRETE", "Arrêtés du 5 janvier 1990 portant nomination (régisseurs d'avances)", "3. M. Martin (Jean), retraité, né à Lyon (Rhône) le 3 mars 1920, fils de Martin (Paul) et de Durand (Anne), décédé à Paris.")]
    [InlineData("ARRETE", "Arrêté du 5 janvier 2021 portant application des articles L. 562 - 3 et suivants du code monétaire et financier", "M. Jean Martin est désigné.")]
    [InlineData("AVIS", "Avis de vacance d'un emploi", "M. Jean Martin est nommé.")]
    public void AnArticleWithoutAPersonOrOutOfScopeIsNot(string nature, string title, string line) =>
        Assert.False(JorfActs.NamesSomeone(nature, title, [line]));

    [Fact]
    public void TheJobMattersNotTheWordHonour() =>
        Assert.True(JorfActs.NamesSomeone("DECRET", "Décret portant nomination du grand chancelier de la Légion d'honneur", ["M. Jean Martin est nommé grand chancelier."]));

    [Theory]
    [InlineData("Au grade d'officier", false)]
    [InlineData("Au grade de commandeur", false)]
    [InlineData("Au grade de colonel", true)]
    public void ADecorationIsKnownByItsHeadings(string heading, bool read) =>
        Assert.Equal(read, JorfActs.NamesSomeone("DECRET", "Décret du 17 mai 1999 portant promotion", [heading, "M. Fictif (Alix)"]));

    [Fact]
    public void EveryArticleToReadIsCountedOnceUnderItsYear()
    {
        var rows = new Jorf().Read(Extrait.TarFolder("jorf"), new("JORF_20261223-220122", "https://exemple.test", new(2026, 12, 23))).ToArray();
        var toRead = rows.OfType<ToRead>().ToArray();
        Assert.Equal(toRead.Length, toRead.Select(r => r.Key).Distinct().Count());
        Assert.All(toRead, r => Assert.InRange(r.Year, 1990, 2026));
        Assert.All(toRead, r => Assert.NotEmpty(r.Questions));
    }
}
