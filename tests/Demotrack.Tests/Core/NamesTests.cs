using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

// Écritures relevées dans les sources du socle.
public sealed class NamesTests
{
    [Theory]
    // Casse, accents, ligatures, apostrophes, traits d'union.
    [InlineData("Samuel", "VALCKE", "samuel", "", "valcke")]
    [InlineData("Catherine", "PÉGARD", "catherine", "", "pegard")]
    [InlineData("Érik", "DU BOISHAMON", "erik", "", "boishamon")]
    [InlineData("Irénée", "JOASSARD", "irenee", "", "joassard")]
    [InlineData("Patricia", "CORRÈZE-LENÉE", "patricia", "", "correzelenee")]
    [InlineData("Anne", "CORNÉE", "anne", "", "cornee")]
    [InlineData("Ghislaine", "Senée", "ghislaine", "", "senee")]
    [InlineData("Xavier", "PRUD'HON", "xavier", "", "prudhon")]
    [InlineData("Émeline", "K/BIDI", "emeline", "", "kbidi")]
    [InlineData("Émeline", "K/Bidi", "emeline", "", "kbidi")]
    [InlineData("Sheherazade", "BENTORKI", "sheherazade", "", "bentorki")]
    [InlineData("Emilie", "SAULES-LE BARS", "emilie", "", "sauleslebars")]
    [InlineData("Solène", "LE COZ-FORTIS", "solene", "", "lecozfortis")]
    [InlineData("Charlotte", "PARMENTIER-LECOCQ", "charlotte", "", "parmentierlecocq")]
    [InlineData("Thilda", "GARBUTT - HAREHOE", "thilda", "", "garbuttharehoe")]
    [InlineData("Anne", "CHANE-KAYE-BONE TAVEL", "anne", "", "chanekayebonetavel")]
    [InlineData("Thibaut", "DE MAISTRE,", "thibaut", "", "maistre")]
    [InlineData("VÃ©ronique", "PUGEAT", "veronique", "", "pugeat")]
    // Particules.
    [InlineData("Maud", "CLOUET DE CRÉPY", "maud", "", "clouetdecrepy")]
    [InlineData("Amélie de", "MONTCHALIN", "amelie", "", "montchalin")]
    [InlineData("Amélie", "de MONTCHALIN", "amelie", "", "montchalin")]
    [InlineData("Guillaume du", "CHAFFAUT", "guillaume", "", "chaffaut")]
    [InlineData("Matias de", "SAINTE LORETTE", "matias", "", "saintelorette")]
    [InlineData("Frédéric de", "CARMOY", "frederic", "", "carmoy")]
    [InlineData("Geoffroy", "Bax de Keating", "geoffroy", "", "baxdekeating")]
    [InlineData("Jean-Jacques", "de Peretti", "jeanjacques", "", "peretti")]
    [InlineData("François", "de Nicolaÿ", "francois", "", "nicolay")]
    [InlineData("Sonia", "de La Provôté", "sonia", "", "laprovote")]
    [InlineData("Guy", "De La Verpilliere", "guy", "", "laverpilliere")]
    [InlineData("Isabelle", "DE CARLI", "isabelle", "", "carli")]
    [InlineData("Gilles", "d'Ettore", "gilles", "", "ettore")]
    [InlineData("Philippe", "de Bourgoing", "philippe", "", "bourgoing")]
    [InlineData("Thierry", "du Peloux de Praron", "thierry", "", "pelouxdepraron")]
    [InlineData("Gabrielle", "DE NADAILLAC", "gabrielle", "", "nadaillac")]
    [InlineData("Constance", "de Pélichy", "constance", "", "pelichy")]
    [InlineData("Amandine", "de Bonet d Oléon", "amandine", "", "bonetdoleon")]
    [InlineData("Marguerite", "COSTA de BEAUREGARD", "marguerite", "", "costadebeauregard")]
    [InlineData("Augustin", "de Romanet de Beaune", "augustin", "", "romanetdebeaune")]
    [InlineData("Bernard", "DE BENOIST DE GENTISSART", "bernard", "", "benoistdegentissart")]
    [InlineData("Adeline", "Hubert-de Calan", "adeline", "", "hubertdecalan")]
    [InlineData("Manon", "DOMINGUES DOS SANTOS", "manon", "", "dominguesdossantos")]
    [InlineData("Monique", "Cerisier-ben Guiga", "monique", "", "cerisierbenguiga")]
    // « Le », « Van » et « Ben » font partie du nom.
    [InlineData("Jean-Marc", "LE MARTIN", "jeanmarc", "", "lemartin")]
    [InlineData("Victor", "Le Monier", "victor", "", "lemonier")]
    [InlineData("Christophe", "LE DORVEN", "christophe", "", "ledorven")]
    [InlineData("Renaud", "LE BRETON DE VANNOISE", "renaud", "", "lebretondevannoise")]
    [InlineData("Suzanne", "VON COESTER", "suzanne", "", "voncoester")]
    [InlineData("Véronique", "Van Tichelen", "veronique", "", "vantichelen")]
    [InlineData("Philippe", "VAN DE MAELE", "philippe", "", "vandemaele")]
    // Prénoms composés et prénoms secondaires.
    [InlineData("jean louis", "roumegas", "jeanlouis", "", "roumegas")]
    [InlineData("Jean jacques", "Mirande", "jeanjacques", "", "mirande")]
    [InlineData("jean baptiste", "gagnoux", "jeanbaptiste", "", "gagnoux")]
    [InlineData("Jean-Baptiste", "MARIE", "jeanbaptiste", "", "marie")]
    [InlineData("Marie-Josèphe", "AILLERIE épouse HAMARD", "mariejosephe", "", "aillerie|hamard")]
    [InlineData("Marie-Renée", "DESROSES", "marierenee", "", "desroses")]
    [InlineData("Frédéric Pierre", "Vos", "frederic", "pierre", "vos")]
    [InlineData("Maud Maïda Yvelise", "PETIT", "maud", "maida yvelise", "petit")]
    [InlineData("Emmanuel, Francis", "Maurel", "emmanuel", "francis", "maurel")]
    [InlineData("Emmanuelle,Christelle,Germaine", "Coint", "emmanuelle", "christelle germaine", "coint")]
    [InlineData("Bibi,Fatumati", "CHANFI", "bibi", "fatumati", "chanfi")]
    [InlineData("Ah Ky Tuahu", "TEMARII", "ah", "ky tuahu", "temarii")]
    // Nom de naissance et nom d'usage.
    [InlineData("Françoise", "RAGUENEAU née OBRY", "francoise", "", "ragueneau|obry")]
    [InlineData("Martine", "Gilles épouse Vassal", "martine", "", "gilles|vassal")]
    [InlineData("Béatrice", "FLORES EPOUSE LE GAYIC", "beatrice", "", "flores|legayic")]
    [InlineData("Sandrine Danielle Jeanne", "MAURIN née VERDOUX", "sandrine", "danielle jeanne", "maurin|verdoux")]
    // Titres, initiales et précisions.
    [InlineData("Dr. Thierry", "PEYRARD", "thierry", "", "peyrard")]
    [InlineData("K.", "BEN SLIMANE", "k", "", "benslimane")]
    [InlineData("Alexandra", "Martin (Alpes-Maritimes)", "alexandra", "", "martin")]
    [InlineData("Alexandra", "MARTIN (GIRONDE)", "alexandra", "", "martin")]
    public void ARealSpellingBecomesComparable(string given, string family, string first, string others, string families)
    {
        var name = Names.Read(given, family)!;
        Assert.Equal((first, others, families), (name.First, string.Join(' ', name.Others), string.Join('|', name.Families.Select(f => f.Key))));
    }

    [Fact]
    public void AListedNameIsReadFamilyFirst()
    {
        Assert.Equal(("Pierre Laurent", "Giraud"), Names.ReadListed("M. Giraud (Pierre, Laurent)"));
        Assert.Equal(("Stéphanie", "MEYNARDI"), Names.ReadListed("Mme MEYNARDI (Stéphanie)"));
        Assert.Null(Names.ReadListed("M. Samuel VALCKE"));
        var (given, family) = Names.ReadListed("M. Giraud (Pierre, Laurent)")!.Value;
        Assert.Equal(("pierre", "laurent"), (Names.Read(given, family)!.First, Assert.Single(Names.Read(given, family)!.Others)));
    }

    [Fact]
    public void AnUnknownNameIsNeverComparable()
    {
        Assert.Null(Names.Read("<indéterminé>", "<indéterminé>"));
        Assert.Null(Names.Read("", "MARTIN"));
    }
}
