namespace Demotrack.Canonical;

internal sealed record EnrichmentResult(string Outcome, TimeSpan? RecheckAfter = null, bool Retryable = false,
    string? Continuation = null, bool AlreadySettled = false)
{
    public override string ToString() =>
        $"{nameof(EnrichmentResult)} {{ Outcome = {Outcome}, RecheckAfter = {RecheckAfter}, Retryable = {Retryable} }}";
}

internal enum EnrichmentExecution
{
    Worker = 1,
    CommandLine
}

internal interface IEnrichmentProvider
{
    string Kind { get; }
    Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token);
}
