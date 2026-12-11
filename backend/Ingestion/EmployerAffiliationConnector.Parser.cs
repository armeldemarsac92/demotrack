using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Ingestion;

internal sealed partial class EmployerAffiliationConnector
{
    private const RegexOptions FrenchText = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Month = "(?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)";
    private const string RoleTitle = "(?:consultant(?:e)?|conseill(?:er|ère)|direct(?:eur|rice)|responsable|chef(?:fe)?|président(?:e)?|chargé(?:e)?|associé(?:e)?|collaborat(?:eur|rice)|juriste|avocat(?:e)?|délégué(?:e)?)";
    private const string RoleModifier = "(?:adjoint(?:e)?|général(?:e)?|exécut(?:if|ive)|principal(?:e)?|senior|junior|juridique|technique|stratégique|chargé(?:e)?)";
    private const string ModifiedRole = $@"{RoleTitle}(?:[ -]{RoleModifier}){{0,2}}";
    private const string RoleField = @"(?:(?:au pôle|en|de la|du|des|aux|à la|à l'équipe) |(?:de l'|d'))";
    private const string FieldWord = @"[\p{L}\p{M}][\p{L}\p{M}'&-]*";
    // A compact card supplies no surrounding sentence to distinguish a duty from an organization.
    private const string TeamRoleField = @"(?:affaires (?:publiques|institutionnelles|européennes)|" +
        @"relations (?:institutionnelles|publiques|extérieures)|communication(?: interne| externe| institutionnelle)?|" +
        @"investissements?|stratégie|développement|opérations|finances?)";
    private const string Headings = "h1, h2, h3, h4, h5, h6";
    private const string WebsiteOwner = @"\Apropriétaire(?: du site(?: internet| web)?)? ?: *";

    private static bool IsLegalLabel(string label) => label.ToLowerInvariant() is
        "mentions légales" or "mentions legales" or "informations légales" or "informations legales";

    private static bool IsTeamLabel(string label) => label.ToLowerInvariant() is
        "équipe" or "equipe" or "notre équipe" or "notre equipe" or "l'équipe" or "l'equipe";

    private static bool IsPublisherLabel(string label) => label.TrimEnd(' ', ':').ToLowerInvariant() is
        "éditeur" or "éditeur du site" or "éditeur du site internet" or "éditeur du site web" or "édition du site";

    private static string? FindPublisher(IDocument document, string siren)
    {
        if (!document.QuerySelectorAll("h1").Any(heading => IsEditorial(heading) && IsLegalLabel(Normalize(heading.TextContent))))
            return null;

        var claims = new List<(string Identifier, string Locator)>();
        var hasPublisherStatement = false;
        var statements = document.QuerySelectorAll("p, li, dd").Where(IsEditorial)
            .Select(block => Normalize(block.TextContent)).ToArray();
        foreach (var statement in statements)
        {
            if (PublisherStatement().Match(statement) is { Success: true } publisher)
            {
                hasPublisherStatement = true;
                var identity = statement[publisher.Length..];
                var boundary = SentenceEnd().Match(identity);
                AddPublisherClaims(claims, boundary.Success ? identity[..boundary.Index] : identity,
                    "Mentions légales, paragraphe d’identification de l’éditeur");
            }
        }

        foreach (var heading in document.QuerySelectorAll("h2, h3, h4"))
        {
            if (!IsEditorial(heading) || !IsPublisherLabel(Normalize(heading.TextContent)))
                continue;

            hasPublisherStatement = true;
            var section = new StringBuilder();
            for (var block = heading.NextElementSibling; block is not null && section.Length < 1200; block = block.NextElementSibling)
            {
                if (block.Matches(Headings) || block.QuerySelector(Headings) is not null)
                    break;
                if (IsEditorial(block))
                    section.Append(Normalize(block.TextContent)).Append('\n');
            }
            AddPublisherClaims(claims, section.ToString(), "Mentions légales, rubrique « Éditeur du site »");
        }

        if (hasPublisherStatement)
            return claims.Count != 0 && claims.All(claim => claim.Identifier == siren) ? claims[0].Locator : null;

        var owners = statements.Where(statement => OwnerLabel().IsMatch(statement)).ToArray();
        if (owners is not [{ Length: <= 1200 } owner] || OwnerRegistration().Match(owner) is not { Success: true } registration)
            return null;

        var remainder = owner[registration.Length..];
        bool IsOwnersSiret(Match match)
        {
            var siret = RegistrationNumber(match);
            return EntrepriseConnector.IsSiret(siret) && siret.StartsWith(siren, StringComparison.Ordinal);
        }

        return IsOwnersSiret(registration) && OwnerSiret().Matches(remainder).All(IsOwnersSiret) &&
            PublisherIdentifier().Matches(remainder).All(match => RegistrationNumber(match) == siren)
            ? "Mentions légales, paragraphe « Propriétaire », SIRET" : null;
    }

    private static void AddPublisherClaims(List<(string Identifier, string Locator)> claims, string statement, string locator) =>
        claims.AddRange(PublisherIdentifiers(statement).Select(identifier => (identifier, locator)));

    private static IEnumerable<string> PublisherIdentifiers(string statement)
    {
        var hosting = HostingText().Match(statement);
        var length = Math.Min(hosting.Success ? hosting.Index : statement.Length, 1200);
        foreach (Match match in PublisherIdentifier().Matches(statement[..length]))
            yield return RegistrationNumber(match);
    }

    private static string RegistrationNumber(Match match) => match.Groups["id"].Value.Replace(" ", "");

    private static string? FindTeamCardRole(IElement team, string fullName)
    {
        var names = team.QuerySelectorAll(Headings).Where(heading => IsTeamContent(team, heading) &&
            Normalize(heading.TextContent).Equals(fullName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (names is not [var name] || name.Closest("article") is not { } card || !IsTeamContent(team, card) ||
            name.QuerySelector("blockquote, q, [hidden], [aria-hidden='true']") is not null ||
            name.NextElementSibling is not { } job || !job.Matches("p") || !IsEditorial(job) ||
            job.QuerySelector("blockquote, q, [hidden], [aria-hidden='true'], a[href]") is not null ||
            card.QuerySelectorAll(Headings).Count(IsEditorial) != 1 || card.QuerySelectorAll("p").Count(IsEditorial) != 1)
            return null;

        var title = Normalize(job.TextContent);
        return TeamCardRole().IsMatch(title) && !OtherAffiliation().IsMatch(title) ? title : null;
    }

    private static IElement? FindTeamSection(IDocument document, string fragment, out bool historicalTeam)
    {
        IElement? team;
        if (fragment.Length == 0)
        {
            var headings = document.QuerySelectorAll("h1").Where(IsTeamHeading).ToArray();
            team = headings is [var heading] ? heading.Closest("section, main") ?? document.Body : null;
        }
        else
        {
            var id = Uri.UnescapeDataString(fragment[1..]);
            var targets = document.QuerySelectorAll("[id]").Where(element => element.Id == id).ToArray();
            team = targets is [var section] && section.Matches("section") && IsEditorial(section) &&
                section.QuerySelectorAll($"{Headings}, p").Any(label => label.Closest("section, article") == section && IsTeamHeading(label))
                ? section : null;
        }

        historicalTeam = team is not null && team.QuerySelectorAll($"{Headings}, [role='heading']").Any(heading =>
            IsTeamContent(team, heading) && heading.Closest("article") is null && FormerTeamHeading().IsMatch(Normalize(heading.TextContent)));
        return historicalTeam ? null : team;
    }

    private static bool IsTeamContent(IElement team, IElement element) => team.Contains(element) && IsEditorial(element) &&
        element.Closest("section, [role='region']") == team.Closest("section, [role='region']");

    private static bool IsTeamHeading(IElement label) => IsEditorial(label) && IsTeamLabel(Normalize(label.TextContent));

    private static Role? FindRole(IDocument document, string fullName, string givenName, DateTimeOffset collectedAt)
    {
        var headings = document.QuerySelectorAll("h1").Where(heading => IsEditorial(heading) &&
            Normalize(heading.TextContent).Equals(fullName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (headings is not [{ ParentElement: { } container } heading])
            return null;

        var intro = container.QuerySelectorAll("h1, h2, h3, h4, h5, h6, p").SkipWhile(element => element != heading)
            .Skip(1).FirstOrDefault();
        if (intro is null || !intro.Matches("p") || !IsEditorial(intro) || intro.QuerySelector("blockquote, q") is not null)
            return null;

        var statement = Normalize(intro.TextContent);
        if (statement.Length > 2400 || ExplicitDeparture().IsMatch(statement))
            return null;

        var subjectRest = AfterPrefix(statement, fullName) ?? AfterPrefix(statement, givenName);
        var present = subjectRest is null ? Match.Empty : PresentStatement().Match(subjectRest);
        if (present.Success)
            statement = subjectRest![present.Length..];

        var phrase = IntroductoryRole().Match(statement);
        var title = phrase.Groups["role"].Value;
        if (!phrase.Success || OtherAffiliation().IsMatch(title))
            return null;

        if (phrase.Groups["comma"].Success)
        {
            var rest = statement[phrase.Length..];
            var continuation = AfterPrefix(rest, fullName) ?? AfterPrefix(rest, givenName) ??
                AfterPrefix(rest, "il") ?? AfterPrefix(rest, "elle");
            if (OutsideRole().IsMatch(rest) ||
                (!present.Success && (continuation is null || !PresentContinuation().IsMatch(continuation))))
                return null;
        }

        var startRaw = phrase.Groups["start"].Value;
        if (startRaw.Length == 0)
            return new Role(title, null, null);

        if (!MonthAndYear().IsMatch(startRaw) || !DateOnly.TryParseExact($"1 {startRaw.ToLowerInvariant()}", "d MMMM yyyy",
                CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var startedOn))
            return null;

        return startedOn <= DateOnly.FromDateTime(collectedAt.UtcDateTime) ? new Role(title, startedOn, startRaw) : null;
    }

    private static string? AfterPrefix(string statement, string prefix) =>
        statement.Length > prefix.Length && statement[prefix.Length] == ' ' &&
        statement.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? statement[(prefix.Length + 1)..] : null;

    private static bool IsEditorial(IElement element) =>
        element.Closest("aside, footer, nav, [hidden], [aria-hidden='true'], blockquote, q, template") is null;

    private static string Normalize(string value) => Whitespace().Replace(value.Normalize(NormalizationForm.FormC)
        .Replace('’', '\'').Replace('‐', '-').Replace('‑', '-'), " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A(?:(?:le (?:présent )?site|ce site)\b.{0,220}? (?:est )?édité par|(?:éditeur(?: du site(?: internet| web)?)?|édition du site) ?:)[ ]*", FrenchText, 100)]
    private static partial Regex PublisherStatement();

    [GeneratedRegex(WebsiteOwner, FrenchText)]
    private static partial Regex OwnerLabel();

    [GeneratedRegex(WebsiteOwner + @"[^:\d–—]{1,160}? [–—-] société par actions simplifiées? (?:siret ?:? *)?(?<id>[0-9]{3} ?[0-9]{3} ?[0-9]{3} ?[0-9]{5})(?= [–—-] |[.!?]?\z)", FrenchText, 100)]
    private static partial Regex OwnerRegistration();

    [GeneratedRegex(@"\bsiret(?: (?:n[°ºo]|numéro))? *[:.]? *(?<id>[0-9]{3} ?[0-9]{3} ?[0-9]{3} ?[0-9]{5})(?![0-9]| [0-9])", FrenchText, 100)]
    private static partial Regex OwnerSiret();

    [GeneratedRegex(@"\A(?:nos )?(?:anciens?|anciennes?)\b", FrenchText)]
    private static partial Regex FormerTeamHeading();

    [GeneratedRegex(@"\b(?:hébergeur|hébergement|hébergé|hébergée)\b", FrenchText)]
    private static partial Regex HostingText();

    [GeneratedRegex(@"[.!?] (?=\p{Lu})", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"\b(?:siren(?: (?:n[°ºo]|numéro))?|r\.?c\.?s\.?(?: (?:de |du )?[\p{L}\p{M}'-]+){0,5}?(?: sous (?:le )?(?:n[°ºo]|numéro))?) *[:.]? *(?<id>[0-9]{3} ?[0-9]{3} ?[0-9]{3})(?![0-9]| [0-9])", FrenchText, 100)]
    private static partial Regex PublisherIdentifier();

    [GeneratedRegex(@"\A(?:est(?: actuellement)?|occupe (?:actuellement )?le poste de|exerce (?:actuellement )?les fonctions de) ", FrenchText)]
    private static partial Regex PresentStatement();

    [GeneratedRegex($@"\A(?<role>{ModifiedRole}(?: de (?:projet|mission)| {RoleField}{FieldWord}(?: {FieldWord}){{0,7}}?)?)(?: depuis (?<start>[^,.;:!?]{{1,45}}))?(?:(?<comma>, )|[.!?](?= |\z)|\z)", FrenchText, 100)]
    private static partial Regex IntroductoryRole();

    [GeneratedRegex($@"\A{ModifiedRole}(?: de (?:projet|mission)| {RoleField}{TeamRoleField}(?: (?:et|&) (?:{RoleField})?{TeamRoleField})?)?\z", FrenchText, 100)]
    private static partial Regex TeamCardRole();

    [GeneratedRegex(@"\b(?:auparavant|autrefois|ancien(?:ne)?|externe|ex-|futur(?:e)?|indépendant(?:e)?|freelance|chez|auprès|pour|cabinet|groupe|société|entreprise|ministère|association|depuis|jusqu|ne|plus|travaille|travaillait|occupait|exerçait)\b", FrenchText)]
    private static partial Regex OtherAffiliation();

    [GeneratedRegex(@"\A(?:accompagne|conseille|dirige|pilote|assure|intervient|anime|coordonne|supervise|travaille|appuie|est responsable|a la charge|met en œuvre|est chargé|est spécialisée|se consacre|participe|gère)\b", FrenchText)]
    private static partial Regex PresentContinuation();

    [GeneratedRegex(@"\Amais\b|\A[^.!?]{0,160}\btravaille chez\b", FrenchText)]
    private static partial Regex OutsideRole();

    [GeneratedRegex(@"\b(?:a quitté|a cessé d'exercer|ne travaille plus|n'exerce plus|n'y travaille plus|a mis fin à ses fonctions)\b", FrenchText)]
    private static partial Regex ExplicitDeparture();

    [GeneratedRegex($@"\A{Month} [12][0-9]{{3}}\z", FrenchText)]
    private static partial Regex MonthAndYear();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex PublicationTimestamp();

    private sealed record Role(string Title, DateOnly? StartedOn, string? StartRaw);
}
