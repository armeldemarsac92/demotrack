using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfSituationsTests
{
    // Les formes sont celles du Journal officiel, les noms sont changés.
    [Theory]
    [InlineData("M. Jean EXEMPLE, inspecteur général des finances, est placé, sur sa demande, en position de disponibilité à compter du 20 août 2003.", "inspecteur général des finances", JorfSituations.Leave)]
    [InlineData("Pour convenances personnelles (art. 44, al. b) : M. Jean Exemple, magistrat du second grade, pour une durée d'un an.", "position de disponibilité", JorfSituations.Leave)]
    [InlineData("Sont maintenus, sur leur demande, en position de disponibilité : Mme Anne Autre, magistrate ; M. Jean Exemple, magistrat, pour un an.", "magistrat", JorfSituations.Leave)]
    [InlineData("M. Jean Exemple, ingénieur des mines, en disponibilité pour convenances personnelles, est réintégré dans son corps d'origine.", "corps d'origine", JorfSituations.Return)]
    [InlineData("Il est mis fin au détachement de M. Exemple (Jean), ministre plénipotentiaire, auprès de la société Fictive.", "ministre plénipotentiaire", JorfSituations.Return)]
    [InlineData("M. Jean Exemple, directeur adjoint, est placé en position de détachement auprès de la ville de Fiction.", "directeur", JorfSituations.Secondment)]
    [InlineData("Mme Anne Exemple, directrice du travail, est nommée dans l'emploi de secrétaire générale et détachée dans cet emploi pour cinq ans.", "secrétaire générale", JorfSituations.Secondment)]
    [InlineData("M. le général de brigade Exemple (Jean, Lucien), maintenu en position de service détaché.", null, JorfSituations.Secondment)]
    [InlineData("M. le contre-amiral Exemple (Jacques), maintenu dans ses fonctions.", "vice-amiral", JorfSituations.Kept)]
    [InlineData("M. Jean Exemple, inspecteur du Trésor public, est nommé agent comptable intérimaire du groupement.", "agent comptable intérimaire", JorfSituations.Acting)]
    [InlineData("M. Exemple (Jean) est chargé par intérim des fonctions de directeur général du laboratoire.", "directeur général", JorfSituations.Acting)]
    [InlineData("M. Jean Exemple, préfet hors classe, est admis, à sa demande, à faire valoir ses droits à la retraite.", "préfet", JorfSituations.Retirement)]
    [InlineData("Est admis, sur sa demande, à faire valoir ses droits à la retraite, M. Jean Exemple, commissaire divisionnaire.", "commissaire divisionnaire", JorfSituations.Retirement)]
    // Ce que la personne était avant, ou ce qu'une autre personne devient, ne la concerne pas.
    [InlineData("Conseillère : Mme Anne Exemple, magistrate du premier grade placée en position de disponibilité.", "Conseillère", null)]
    [InlineData("M. Jean Exemple, administrateur civil détaché en qualité de sous-préfet, est nommé secrétaire général de la préfecture.", "secrétaire général", null)]
    [InlineData("M. Jean Exemple est nommé trésorier-payeur général, en remplacement de M. Autre, admis à faire valoir ses droits à la retraite.", "trésorier-payeur général", null)]
    [InlineData("En tant que représentant des régimes de retraite : M. Exemple (Claude).", "membre du comité", null)]
    public void ASituationIsReadInTheCitedLine(string line, string? title, string? expected) =>
        Assert.Equal(expected, JorfSituations.Read(line, "Exemple", title, end: expected is JorfSituations.Retirement or JorfSituations.Leave));
}
