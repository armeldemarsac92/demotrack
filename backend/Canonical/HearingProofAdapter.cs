using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

// A connector supplies the verifier for each form it can attest. No transport
// is needed while the admission transaction checks the original bytes.
internal sealed record HearingProofAdapter(Func<HearingAnnexProof, byte[], HearingPassage[]?> ReadAnnex,
    bool AcceptsReviewedSplit = false, string? RequiredAnnexPositionKind = null,
    VerifyHearingMinutes? Minutes = null, HearingReportFormat? Report = null);

internal delegate bool VerifyHearingMinutes(HearingReference reference, byte[] html, string sha256, string url,
    string[] passages, string holder, DateOnly knownBy);

internal sealed record HearingReportFormat(string VersionPrefix, VerifyReportPage Matches);

internal delegate bool VerifyReportPage(ReportPage page, byte[] pdf, string sha256, string url, string[] passages);
