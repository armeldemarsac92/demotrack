using System.Text.Json;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfCabinetTests
{
    [Fact]
    public void DecodesThePublishedAppointmentToTheCitizenshipCabinet()
    {
        const string articleId = "JORFARTI000046114043";
        const string path = "jorf/global/" + articleId + ".xml";
        const string excerpt = "M. Bertrand BEY est nommé directeur adjoint du cabinet au cabinet de la secrétaire d'État auprès du ministre de l'intérieur et des outre-mer, chargée de la citoyenneté, à compter du 16 août 2022.";

        var article = new JorfMeasureArticle("JORFTEXT000000000001", articleId, path,
            "Arrêté portant nomination au cabinet de la secrétaire d’État chargée de la citoyenneté",
            JorfConnector.InstitutionalMeasureKind, [excerpt]);
        var fact = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{articleId}}","kind":"nomination","name":"Bertrand BEY","role":"directeur adjoint du cabinet",
              "effective_at":"2022-08-16","segment":1,"scope_segment":null,"scope_end_segment":null}]}
            """));

        Assert.Equal("jorf:fact:42a5958fdb4226ef22b2b06609da99526a9fe8e83b128c0f7a5f181643106b88", fact.Id);
        Assert.Equal("nomination", fact.Kind);
        Assert.Equal("directeur adjoint du cabinet", fact.ExtractedRoleTitle);
        Assert.Equal("Bertrand BEY", fact.PersonName);
        Assert.Equal("2022-08-16", fact.EffectiveAt);
        Assert.Equal(excerpt, fact.Excerpt);
        Assert.Equal(articleId, fact.ArticleId);
        Assert.Equal($"{path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 1 ({articleId})", fact.Locator);

        var oldFactJson = JsonSerializer.SerializeToElement(fact with { ExtractedRoleTitle = null });
        Assert.False(oldFactJson.TryGetProperty(nameof(JorfFact.ExtractedRoleTitle), out _));
        var oldFact = Assert.IsType<JorfFact>(oldFactJson.Deserialize<JorfFact>());
        Assert.Equal(fact with { ExtractedRoleTitle = null }, oldFact);
    }

    [Fact]
    public void DecodesANameWithAnInvisibleSpaceInTheResponse()
    {
        const string articleId = "JORFARTI000033553589";
        const string heading = "Sont nommés au cabinet du Premier ministre :";
        const string member = "Conseiller technique chargé des relations avec le Parlement : M. Nathanaël BRUSCHI ;";

        var article = new JorfMeasureArticle("JORFTEXT000000000001", articleId, articleId + ".xml",
            "Arrêté relatif à la composition du cabinet du Premier ministre",
            JorfConnector.PrimeMinisterCabinetMeasureKind, [heading, member]);
        var fact = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{articleId}}","kind":"nomination","name":"Natha\u200Bnaël BRUSCHI",
              "role":"Conseiller technique chargé des relations avec le Parlement","effective_at":null,
              "segment":2,"scope_segment":1,"scope_end_segment":null}]}
            """));

        Assert.Equal("Nathanaël BRUSCHI", fact.PersonName);
        Assert.Equal(member, fact.Excerpt);
        Assert.Equal(heading, fact.ContextExcerpt);
    }

    [Fact]
    public void KeepsAppointmentsWhenOneDateHasNoYear()
    {
        const string articleId = "JORFARTI000000000001";
        const string partial = "Conseiller technique : M. Camille MARTIN, à compter du 1er octobre.";
        const string complete = "Conseillère presse : Mme Dominique THOMAS, à compter du 2 octobre 2024.";
        var article = new JorfMeasureArticle("JORFTEXT000000000001", articleId, articleId + ".xml",
            "Arrêté du 1er octobre 2024 relatif à la composition du cabinet du Premier ministre",
            JorfConnector.PrimeMinisterCabinetMeasureKind, [partial, complete]);

        var facts = JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{articleId}}","kind":"nomination","name":"Camille MARTIN","role":"Conseiller technique",
              "effective_at":"1er octobre","segment":1,"scope_segment":null,"scope_end_segment":null},
             {"article":"{{articleId}}","kind":"nomination","name":"Dominique THOMAS","role":"Conseillère presse",
              "effective_at":"2 octobre 2024","segment":2,"scope_segment":null,"scope_end_segment":null}]}
            """);

        Assert.Collection(facts, first =>
        {
            Assert.Null(first.EffectiveAt);
            Assert.Equal(partial, first.Excerpt);
        }, second => Assert.Equal("2024-10-02", second.EffectiveAt));
    }

    [Theory]
    [InlineData("du secrétaire d'Etat, porte-parole du Gouvernement")]
    [InlineData("de la secrétaire d’État auprès du ministre de l'intérieur")]
    public void DecodesCollectiveAppointmentsWithTheirCabinetAndEffectiveDate(string cabinet)
    {
        const string articleId = "JORFARTI000000000001";
        const string member = "Mme Camille ROBIN, conseillère en charge de la communication.";
        var heading = $"Sont nommés au cabinet {cabinet}, à compter du 8 novembre 2021 :";

        var article = new JorfMeasureArticle("JORFTEXT000000000001", articleId, articleId + ".xml",
            $"Arrêté portant nomination au cabinet {cabinet}", JorfConnector.InstitutionalMeasureKind, [heading, member]);
        var fact = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[{"article":"{{articleId}}","kind":"nomination","name":"Camille ROBIN","role":"conseillère",
              "effective_at":"8 novembre 2021","segment":2,"scope_segment":1,"scope_end_segment":null}]}
            """));

        Assert.Equal(articleId, fact.ArticleId);
        Assert.Equal("Camille ROBIN", fact.PersonName);
        Assert.Equal("2021-11-08", fact.EffectiveAt);
        Assert.Equal(member, fact.Excerpt);
        Assert.Equal(heading, fact.ContextExcerpt);
        Assert.EndsWith($", segment 1 ({articleId})", fact.ContextLocator);
        Assert.EndsWith($", segment 2 ({articleId})", fact.Locator);
    }
}
