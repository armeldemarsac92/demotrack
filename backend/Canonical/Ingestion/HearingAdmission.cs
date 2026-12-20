using System.Globalization;
using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

// A release is confined to the annex, its authorized passages and the listed public fields.
internal sealed class HearingRelease(HearingSource adapter, string grant, string grantSha256, DocumentTransfer right,
    string fields, HearingAsset original, HearingAnnexProof? reviewedAnnex, string[] approvedPassages,
    Func<bool> permitted, string? reviewedSplit, byte[]? reportPdf)
{
    internal const string Affiliation = "holder,role,organization";
    internal const string DatedAffiliation = Affiliation + ",hearing_date";

    internal string Source => adapter.Source;
    internal HearingProofAdapter Proof => adapter.Proof;
    internal string Fields => fields;
    internal string? ReviewedSplit => reviewedSplit;
    internal bool Permitted() => permitted();

    // Parse the original once per release, including unselected headings between
    // the cited lines. Each publication then checks the locked capture against it.
    internal HearingAsset? Edition { get; } = reviewedAnnex is null
        ? original
        : reviewedAnnex.Verify(adapter.Proof, original, approvedPassages);

    internal static bool ValidFields(string? fields) => fields is Affiliation or DatedAffiliation;

    internal bool Matches(HearingAnnexProof? annex, HearingReference? hearing, ReportPage? page,
        string version, string url, string hash, string[] passages, string[] locators,
        string? grantId, string? grantHash, string? authorization, string? destination,
        DateTime? publishedOn, DateTime? providerUpdatedAt, string title, string producer, string license)
    {
        if (Edition is null || !right.MayPublish || !ValidFields(Fields) || !Permitted() || grant != grantId || grantSha256 != grantHash ||
            right.Reference != authorization || right.Destination != destination || Edition.Document.Sha256 != grantSha256 ||
            Edition.Document.PublishedOn?.ToDateTime(TimeOnly.MinValue) != publishedOn ||
            Edition.Document.ProviderUpdatedAt?.UtcDateTime != providerUpdatedAt || Edition.Document.Title != title ||
            Edition.Document.Producer != producer || Edition.Document.License != license ||
            Edition.Select(grant) is not { } selected || !selected.Select(p => p.Locator).SequenceEqual(locators) ||
            !selected.Select(p => p.Text).SequenceEqual(passages))
            return false;

        var pieces = grant.Split('|');
        var reading = "hearing-reading:" + DocumentExtraction.Digest(grant);
        if (annex is not null)
            return reviewedAnnex is not null && reviewedAnnex.Locators.SequenceEqual(locators) &&
                hearing is null && page is null && pieces.Length == 2 && version == reading &&
                (ReviewedSplit is null || url.EndsWith(".html", StringComparison.Ordinal) && HearingSplitApproval.Parse(ReviewedSplit) is not null) &&
                Edition.Scope == annex.Scope && Edition.Cover == annex.Cover && Edition.DepositedOn == annex.DepositedOn &&
                annex.Url == url && Edition.Document.Url == url && hash == grantSha256 && locators.SequenceEqual(annex.Locators) &&
                selected.All(p => p.Hearing is null);
        if (reviewedAnnex is not null)
            return false;
        if (hearing is not null)
            return page is null && ReviewedSplit is null && Fields == DatedAffiliation && pieces.Length == 2 && version == reading &&
                hash == grantSha256 && url == Edition.Document.Url + "#" + hearing.Paragraph && selected is [var date, var speaker] &&
                date.Locator == hearing.DateAnchor && speaker.Hearing == hearing && Edition.OriginalDocument is not null;
        return page is not null && ReviewedSplit is null && pieces.Length == 3 && pieces[2].StartsWith("page:", StringComparison.Ordinal) &&
            int.TryParse(pieces[2].AsSpan(5), CultureInfo.InvariantCulture, out var number) && number == page.Number &&
            Proof.Report is { } report && version == report.VersionPrefix + grantSha256 && page.HtmlSha256 == grantSha256 &&
            page.HtmlUrl.StartsWith(Edition.Document.Url + "#", StringComparison.Ordinal) &&
            locators.SequenceEqual(page.Paragraphs.Select(paragraph => page.HtmlUrl[(Edition.Document.Url.Length + 1)..] + "@p" + paragraph)) &&
            reportPdf is not null && report.Matches(page, reportPdf, hash, url, passages);
    }
}

// The operator reviews both successors of one exact line in the approved edition.
// The fingerprints use the literal holder, role and organisation attested by each successor.
internal sealed record HearingSplitApproval(string Locator, string First, string Second)
{
    internal static HearingSplitApproval? Parse(string? value) =>
        value?.Split('|') is [var locator, var first, var second] &&
        !string.IsNullOrWhiteSpace(locator) && first != second &&
        new[] { first, second }.All(key => key.Length == 64 && key.All(char.IsAsciiHexDigitLower))
            ? new(locator, first, second) : null;

    internal static string Successor(string holder, string role, string organization) =>
        DocumentExtraction.Digest(JsonSerializer.Serialize(new { holder, role, organization }));

    internal bool Confirms(PositionReview first, PositionReview second)
    {
        if (first.N is not { } a || second.N is not { } b || a == b ||
            first.Titulaire is not { } holder || holder != second.Titulaire ||
            first.Prenom != second.Prenom || first.Nom != second.Nom ||
            first.Organisme is not { } left || second.Organisme is not { } right || ObservationNames.Normalize(left) == ObservationNames.Normalize(right))
            return false;
        int[] pair = [Math.Min(a, b), Math.Max(a, b)];
        return first.Scission?.Order().SequenceEqual(pair) == true &&
            second.Scission?.Order().SequenceEqual(pair) == true &&
            new[] { Successor(holder, first.Fonction, left), Successor(holder, second.Fonction, right) }
                .ToHashSet(StringComparer.Ordinal).SetEquals([First, Second]);
    }
}

internal static class HearingAdmission
{
    internal static string Question(NormalizedFact[] facts, RawFact[] raw) => JsonSerializer.Serialize(
        facts.Select((fact, i) => new { n = i + 1, citations = fact.Citations(raw) }));

    internal static DocumentPublication[] Publications(Guid attempt, string fingerprint, Guid review,
        NormalizedFact[] facts, RawFact[] raw, PositionReview[] witnesses, HearingAnnexProof annex,
        string[] passages, DateOnly knownBy, string fields, string? reviewedSplit = null, HearingAsset? edition = null,
        HearingReference? hearing = null, ReportPage? page = null, HearingProofAdapter? adapter = null)
    {
        // Missing or repeated answers can hide a competing reading. A complete answer is required.
        if (!HearingRelease.ValidFields(fields) || witnesses.Length != facts.Length ||
            !witnesses.Select(w => w.N).Order().SequenceEqual(Enumerable.Range(1, facts.Length).Select(i => (int?)i)))
            return [];

        var split = HearingSplitApproval.Parse(reviewedSplit);
        if (reviewedSplit is not null && split is null)
            return [];
        var splitRow = split is null ? 0 : Array.IndexOf(annex.Locators, split.Locator) + 1;
        if (split is not null && splitRow == 0)
            return [];
        var splitWitnesses = witnesses.Where(w => w.PassageTitulaire == splitRow).ToArray();
        var splitVerified = split is not null && splitWitnesses is [var first, var second] &&
            first.AnchoredHearing(passages) && second.AnchoredHearing(passages) && split.Confirms(first, second);

        List<DocumentPublication> result = [];
        foreach (var witness in witnesses.OrderBy(w => w.N))
        {
            var index = witness.N!.Value;
            var fact = facts[index - 1];
            if (!witness.AnchoredHearing(passages) || witness.PassageTitulaire is not { } row ||
                fact is not { Modalite: "affirme", Debut: null, Fin: null, Representant: null } ||
                fact.Nature != "exercice" && !(hearing is null && fact.Nature == "autre") ||
                fact.N <= 0 || fact.N > raw.Length ||
                fact.Titulaire != witness.Titulaire || fact.Fonction != witness.Fonction || fact.Organisme != witness.Organisme)
                continue;

            var splitMember = splitVerified && row == splitRow;
            if (row == splitRow && !splitMember || !splitMember && witness.Scission is not null)
                continue;
            var cited = fact.Citations(raw);
            var occurrence = raw[fact.N - 1].Citations.Where(c => c.Passage == row).ToArray();
            if (DocumentNormalization.Literal(occurrence, fact.Titulaire) is null ||
                DocumentNormalization.Literal(occurrence, fact.Fonction) is null ||
                DocumentNormalization.Literal(occurrence, fact.Organisme) is null ||
                !Unambiguous(row, passages[row - 1], witness.Titulaire!, facts, raw, witnesses, hearing is null, splitMember))
                continue;
            var numbers = cited.Select(c => c.Passage).Distinct().Order().ToArray();
            if (!numbers.SequenceEqual(witness.Preuves.Select(c => c.Passage).Distinct().Order()))
                continue;

            var subject = hearing?.Reference(annex.Url) ?? (page is null ? annex.Url + "#" + annex.Locators[row - 1] :
                $"{page.HtmlUrl}@{page.Paragraphs[row - 1]}");
            var kind = hearing is null ? "hearing_list" : "hearing";
            var check = new PositionVerification(index, numbers, fact.Nature, witness.Fonction, witness.Organisme,
                PositionKind: "professional_affiliation")
            { Review = review };
            if (hearing is null && page is null && edition is not null && fields == HearingRelease.DatedAffiliation && witness.PassageAudition is { } datePassage &&
                DocumentNormalization.CheckDate(witness.Preuves.Where(c => c.Passage == datePassage).ToArray(), witness.Audition) is { Valeur.Length: 10 } date &&
                DocumentNormalization.CheckDate(cited.Where(c => c.Passage == datePassage).ToArray(), date) is not null)
            {
                var dated = check with { HearingOn = DateOnly.ParseExact(date.Valeur, "yyyy-MM-dd"), HearingDatePassage = datePassage };
                if (annex.MatchesDate(dated, subject, passages, knownBy, edition.Passages))
                    check = dated;
            }
            if (!check.Matches(witness.Titulaire!, kind, facts, raw, passages) ||
                (hearing is not null ? fields != HearingRelease.DatedAffiliation || row != 2 || edition is not { OriginalDocument: { } html } ||
                    adapter?.Minutes is not { } verify || !verify(hearing, html, edition.Document.Sha256, edition.Document.Url + "#" + hearing.Paragraph, passages, witness.Titulaire!, knownBy) :
                    page is not null ? !page.Identifies(subject, raw[fact.N - 1], witness.Titulaire!, check.Title) :
                    !annex.Identifies(subject, raw[fact.N - 1], witness.Titulaire!, check.Title)))
                continue;
            result.Add(new DocumentPublication(attempt, fingerprint, subject, witness.Prenom!, witness.Nom!, kind, [check], true,
                ReviewedSplit: splitMember ? subject : null));
        }
        // Both independently verified successors are necessary for the reviewed split.
        if (result.Count(p => p.ReviewedSplit is not null) != 2)
            result.RemoveAll(p => p.ReviewedSplit is not null);
        return result.ToArray();
    }

    // A list can name several people in one paragraph. A speaker label and an
    // explicitly reviewed split still have to account for the entire row.
    private static bool Unambiguous(int row, string passage, string holder, NormalizedFact[] facts, RawFact[] raw,
        PositionReview[] witnesses, bool list, bool split)
    {
        var name = ObservationNames.Normalize(holder);
        var spans = DocumentNormalization.Occurrences(row, passage, holder).ToArray();
        bool Competes(string? other)
        {
            if (!list || split || string.IsNullOrWhiteSpace(other) || ObservationNames.Normalize(other) == name)
                return true;
            // A shorter reading of the same words does not establish a second person.
            var otherSpans = DocumentNormalization.Occurrences(row, passage, other).ToArray();
            return otherSpans.Length == 0 || otherSpans.Any(candidate => spans.Any(candidate.Overlaps));
        }

        var expected = split ? 2 : 1;
        return name.Length > 0 && spans.Length > 0 &&
            witnesses.Count(w => w.PassageTitulaire == row && Competes(w.Titulaire)) == expected &&
            facts.Count(f => f.Fonction is not null && f.Citations(raw).Any(c => c.Passage == row) &&
                Competes(f.Titulaire)) == expected;
    }

    internal static bool Matches(DocumentPublication supplied, DocumentPublication expected) =>
        supplied.ReviewedSplit == expected.ReviewedSplit && supplied.SubjectReference == expected.SubjectReference && supplied.GivenName == expected.GivenName &&
        supplied.FamilyName == expected.FamilyName && supplied.AssertionKind == expected.AssertionKind &&
        supplied.Facts is [var check] && expected.Facts is [var verified] && check.Passages.SequenceEqual(verified.Passages) &&
        check with { Passages = verified.Passages } == verified;
}
