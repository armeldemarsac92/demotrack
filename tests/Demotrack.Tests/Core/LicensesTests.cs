using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

// Règle 8 d'AGENTS.md : Licence ouverte, CC0 ou CC BY, rien d'autre.
public sealed partial class LicensesTests
{
    [Fact]
    public void EverySourceIsUnderAnOpenLicense() => Assert.All(Registry.Sources, source => Assert.Matches(Open(), source.License));

    [Theory]
    [InlineData("Licence INPI · Registre national des entreprises")]
    [InlineData("ODbL 1.0 · DataParl")]
    [InlineData("CC BY-NC 4.0 · Exemple")]
    [InlineData("Tous droits réservés")]
    public void AnyOtherLicenseIsRefused(string license) => Assert.DoesNotMatch(Open(), license);

    [GeneratedRegex(@"^(Licence ouverte|CC0|CC BY)(?![\w-])")]
    private static partial Regex Open();
}
