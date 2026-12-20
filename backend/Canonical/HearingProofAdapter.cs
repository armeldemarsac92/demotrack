using AngleSharp.Html.Parser;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

// The registered source determines which documentary forms and reviewed facts may be admitted.
internal sealed record HearingProofAdapter(Func<HearingAnnexProof, byte[], HearingPassage[]?> ReadAnnex,
    bool AcceptsReviewedSplit = false, string? RequiredAnnexPositionKind = null,
    bool AcceptsMinutes = false, bool AcceptsReportPage = false)
{
    internal static readonly HearingProofAdapter Assemblee = new(ReadAssembleeAnnex,
        AcceptsReviewedSplit: true, AcceptsReportPage: true);

    internal static readonly HearingProofAdapter Senate = new(ReadSenateAnnex,
        RequiredAnnexPositionKind: "professional_affiliation", AcceptsMinutes: true);

    private static HearingPassage[]? ReadAssembleeAnnex(HearingAnnexProof annex, byte[] original)
    {
        if (!AssembleeHearingConnector.IsReportKey(annex.Scope) ||
            annex.Url != AssembleeHearingConnector.OfficialReportUrl(annex.Scope).AbsoluteUri ||
            annex.Cover != annex.Url || !HearingAnnexProof.CompleteHtml(original))
            return null;
        using var stream = new MemoryStream(original);
        using var html = new HtmlParser().ParseDocument(stream);
        return AssembleeHearingConnector.ReadAnchoredPassages(html, annex.Scope, CancellationToken.None);
    }

    private static HearingPassage[]? ReadSenateAnnex(HearingAnnexProof annex, byte[] original) =>
        annex.DepositedOn is { } deposit
            ? SenatHearingObservations.ProofPassages(annex.Scope, annex.Url, annex.Cover, deposit, original)
            : null;
}
