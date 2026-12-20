using Demotrack.Canonical.Ingestion;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal enum BiographyPositionNature { Exercise, Appointment }

internal sealed record BiographyReadingContract(BiographyPositionNature[] Natures, bool RequiresSingleDatedRole)
{
    internal bool Accepts(BiographyVerifiedRole[] roles) => roles.All(role => Natures.Contains(role.Proposal.Nature)) &&
        (!RequiresSingleDatedRole || roles is [{ Start.Length: 10, End: null }]);
}

internal sealed record BiographyPositionProposal(int Index, string Holder, BiographyPositionNature Nature, string Title, string Organization,
    CitedDate? Start, CitedDate? End, RawCitation[] Citations)
{
    internal string NatureCode => Nature == BiographyPositionNature.Appointment ? "nomination" : "exercice";
}

internal sealed record BiographyVerifiedRole(BiographyPositionProposal Proposal, string? Start, string? End, RawCitation[] Citations);

internal static class BiographyPositionVerification
{
    internal static BiographyPositionProposal[] Proposals(BiographyNoticeInput input, NormalizedFact[] normalized, RawFact[] raw, BiographyReadingContract contract) =>
        DocumentNormalization.Check(normalized, raw).Select((fact, index) =>
        {
            var holder = fact.Titulaire ?? input.Subject;
            var citations = fact.Citations(raw);
            BiographyPositionNature? nature = fact.Nature switch
            {
                "nomination" => BiographyPositionNature.Appointment,
                "exercice" => BiographyPositionNature.Exercise,
                _ => null
            };
            if (fact.Modalite != "affirme" || nature is not { } relation || !contract.Natures.Contains(relation) ||
                string.IsNullOrWhiteSpace(holder) || !holder.Contains(' ') || input.Subject is not null && holder != input.Subject ||
                fact.Fonction is not { Length: > 0 } title || fact.Organisme is not { Length: > 0 } employer ||
                !citations.Any(c => c.Passage > 1) || !input.Passages[0].Contains(holder, StringComparison.Ordinal))
                return null;
            return new BiographyPositionProposal(index + 1, holder, relation, title, employer,
                relation == BiographyPositionNature.Appointment ? fact.Date : fact.Debut, fact.Fin, citations);
        }).OfType<BiographyPositionProposal>().ToArray();

    internal static BiographyVerifiedRole[] Verify(BiographyNoticeInput input, BiographyPositionProposal[] proposals, PositionReview[] reviews) =>
        proposals.Select(proposal =>
        {
            var witnesses = reviews.Where(r => r.N == proposal.Index && r.AnchoredDocument(input.Passages))
                .DistinctBy(r => Digest(r)).ToArray();
            if (witnesses is not [var review] || !review.Affirmee || review.Titulaire != proposal.Holder || review.Nature != proposal.NatureCode ||
                review.Fonction != proposal.Title || review.Organisme != proposal.Organization ||
                !review.Preuves.Any(c => c.Passage > 1 && proposal.Citations.Any(p => p.Passage == c.Passage)))
                return null;
            var start = DocumentNormalization.CheckDate(review.Preuves.Where(c => c.Passage > 1).ToArray(), review.Debut);
            var end = DocumentNormalization.CheckDate(review.Preuves.Where(c => c.Passage > 1).ToArray(), review.Fin);
            if (start?.Valeur != proposal.Start?.Valeur || end?.Valeur != proposal.End?.Valeur ||
                start?.Valeur is { } first && end?.Valeur is { } last && PositionVerification.After(first, last))
                return null;
            return new BiographyVerifiedRole(proposal, start?.Valeur, end?.Valeur, proposal.Citations.Concat(review.Preuves).Distinct().ToArray());
        }).OfType<BiographyVerifiedRole>().DistinctBy(r => (r.Proposal.Holder, r.Proposal.Title, r.Proposal.Organization, r.Start, r.End)).ToArray();
}
