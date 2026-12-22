using System.Globalization;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal sealed record BodaccDepositReference(string Id, string Issue, int Number)
{
    internal static BodaccDepositReference? Parse(string? id)
    {
        if (id is not { Length: >= 10 and <= 15 } || id[0] != 'C' ||
            !id.Skip(1).All(char.IsAsciiDigit) ||
            !int.TryParse(id.AsSpan(9), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number <= 0 || id[9] == '0' || id[1] == '0' || id.Substring(5, 4) == "0000")
            return null;

        return new(id, id[1..9], number);
    }

    // BODACC C has a native year/issue sequence and a number within the issue.
    // The six low decimal digits reserve the full admitted notice number.
    internal long Revision => long.Parse(Issue, CultureInfo.InvariantCulture) * 1_000_000 + Number;
}

internal sealed record BodaccPriorDeposit(string Publication, string Issue, int Number, string Date)
{
    internal bool RefersTo(BodaccDepositReference reference) =>
        Publication == "BODACC C" && Issue == reference.Issue && Number == reference.Number;

    internal bool HasDate(DateOnly date) =>
        DateOnly.TryParseExact(Date.Replace('\u00a0', ' ').Replace('\u202f', ' '),
            ["yyyy-MM-dd", "d MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None,
            out var published) && published == date;
}

internal sealed record BodaccDepositNotice(BodaccDepositReference Reference, DateOnly PublishedOn,
    string Type, BodaccPriorDeposit? Previous)
{
    internal static BodaccDepositNotice Read(JsonElement entry)
    {
        var reference = BodaccDepositReference.Parse(entry.GetProperty("id").GetString());
        var type = entry.GetProperty("typeavis").GetString();
        var previous = ReadPrevious(entry);
        if (reference is null || entry.GetProperty("publicationavis").GetString() != "C" ||
            entry.GetProperty("familleavis").GetString() != "dpc" ||
            entry.GetProperty("parution").GetString() != reference.Issue ||
            entry.GetProperty("numeroannonce").GetInt32() != reference.Number ||
            !BodaccAccountDeposit.TryDate(entry.GetProperty("dateparution").GetString(), out var published) ||
            int.Parse(reference.Issue.AsSpan(0, 4), CultureInfo.InvariantCulture) != published.Year ||
            type is not ("annonce" or "rectificatif" or "annulation") ||
            (type == "annonce") != (previous is null))
            throw new InvalidDataException("Le BODACC ne fournit pas un avis de dépôt cohérent.");

        return new(reference, published, type, previous);
    }

    internal static BodaccPriorDeposit? ReadPrevious(JsonElement entry)
    {
        var value = entry.GetProperty("parutionavisprecedent").GetString();
        if (value is null)
            return null;
        using var json = JsonDocument.Parse(value, BodaccAccountDeposit.SourceJson);
        var previous = json.RootElement;
        var publication = previous.GetProperty("nomPublication").GetString();
        var issue = previous.GetProperty("numeroParution").GetString();
        var notice = previous.GetProperty("numeroAnnonce").GetString();
        var date = previous.GetProperty("dateParution").GetString();
        if (publication is not ("BODACC A" or "BODACC B" or "BODACC C") ||
            issue is not { Length: 8 } || !issue.All(char.IsAsciiDigit) ||
            notice is not { Length: > 0 } || !notice.All(char.IsAsciiDigit) ||
            !int.TryParse(notice, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number <= 0 || string.IsNullOrWhiteSpace(date))
            throw new InvalidDataException("Une référence structurée d’avis précédent est illisible.");

        return new(publication, issue, number, date);
    }
}

internal sealed record BodaccAccountDeposit(BodaccDepositNotice Notice, string Siren, string Name,
    DateOnly? ClosingDate, string? ClosingRaw, string? DepositType)
{
    internal const string Records = "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records";
    internal const string NoticeFields = "id,publicationavis,parution,numeroannonce,dateparution,typeavis,familleavis,parutionavisprecedent";
    internal const string Fields = NoticeFields + ",registre,listepersonnes,depot";
    internal const string Producer = "Direction de l’information légale et administrative";
    internal static readonly JsonDocumentOptions SourceJson = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    internal static string NoticeUrl(string id) =>
        $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}";

    internal static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
        date != default;

    internal static BodaccAccountDeposit Read(JsonElement entry)
    {
        var notice = BodaccDepositNotice.Read(entry);
        // The API exposes people in an embedded JSON string. Read only the
        // attested legal entity; never persist the embedded contact/address data.
        var peopleField = entry.GetProperty("listepersonnes").GetString()
            ?? throw new InvalidDataException("Le dépôt ne comporte pas de personne morale structurée.");
        using var people = JsonDocument.Parse(peopleField, SourceJson);
        var company = people.RootElement.GetProperty("personne");
        if (company.GetProperty("typePersonne").GetString() != "pm")
            throw new InvalidDataException("Le dépôt doit désigner une personne morale.");

        var registration = company.GetProperty("numeroImmatriculation");
        var siren = NormalizeSiren(registration.GetProperty("numeroIdentification").GetString());
        var name = company.GetProperty("denomination").GetString();
        var registry = entry.GetProperty("registre");
        if (registration.GetProperty("codeRCS").GetString() != "RCS" ||
            !EntrepriseConnector.IsSiren(siren) || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            registry.GetArrayLength() == 0 || registry.EnumerateArray().Any(item => NormalizeSiren(item.GetString()) != siren))
            throw new InvalidDataException("Le dépôt ne fournit pas une immatriculation RCS concordante.");

        var deposit = entry.GetProperty("depot").GetString();
        if (notice.Type == "annulation")
        {
            if (deposit is not null)
                throw new InvalidDataException("L’annulation contient un dépôt de comptes inattendu.");
            return new(notice, siren!, name, null, null, null);
        }

        if (deposit is null)
            throw new InvalidDataException("Le dépôt de comptes structuré est absent.");
        using var json = JsonDocument.Parse(deposit, SourceJson);
        var raw = json.RootElement.GetProperty("dateCloture").GetString();
        var depositType = json.RootElement.GetProperty("typeDepot").GetString();
        if (!TryDate(raw, out var closing) || closing > notice.PublishedOn ||
            string.IsNullOrWhiteSpace(depositType) || depositType.Any(char.IsControl))
            throw new InvalidDataException("Le dépôt ne comporte pas une date native de clôture cohérente.");

        return new(notice, siren!, name, closing, raw, depositType);
    }

    private static string? NormalizeSiren(string? value) => value is { Length: 11 } && value[3] == ' ' && value[7] == ' '
        ? value.Remove(7, 1).Remove(3, 1)
        : value;
}
