using System.Text;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class OrgNamesTests
{
    // 127 libellés déclarés à la HATVP et 6 composés (« S.N.C.F. », « CNR »…). « autre » : deux organismes que leur nom rapproche à tort.
    private static readonly string[][] Pairs = [.. Encoding.UTF8.GetString(Extrait.Bytes("organismes.csv")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim('\r').Split(';'))];

    [Fact]
    public void RealLabelsAreComparedAsAReaderWould()
    {
        Assert.True(Pairs.SelectMany(p => p.Skip(1)).Distinct().Count() >= 100 && Pairs.Count(p => p[0] == "autre") >= 30);
        var acronyms = OrgNames.Acronyms(Pairs.SelectMany(p => p.Skip(1)).Select(OrgNames.Read));
        Assert.Empty(Pairs.Where(p => Resolve(p[1]).Allows(Resolve(p[2])) != (p[0] == "même")).Select(p => string.Join(" ; ", p)));

        OrgName Resolve(string label) => OrgNames.Read(label) is var name && acronyms.TryGetValue(name.Key, out var key) ? name with { Key = key } : name;
    }

    [Theory]
    [InlineData("Com des p'tits pains - Gérant", "Gérant", null)]
    [InlineData("Présidente de l'Association des Gîtes et Chambres d'Hôtes labellisés de Haute-Marne.", "Présidente", "association")]
    [InlineData("gérant SARL DURAND", "gérant", "sarl")]
    [InlineData("Gérant salarié", null, null)]
    public void AJobMixedWithTheEmployerIsSetAside(string label, string? role, string? form) =>
        Assert.Equal((role, form), (OrgNames.Read(label).Role, OrgNames.Read(label).Form));

    [Theory]
    [InlineData("sncf", "societe nationale chemins fer francais", true)]
    [InlineData("arec", "agence regionale energie climat ile france", false)]
    public void AnAcronymAbbreviatesTheWholeName(string acronym, string key, bool expected) => Assert.Equal(expected, OrgNames.IsAcronym(acronym, key));
}
