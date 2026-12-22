namespace Demotrack.Canonical.Ingestion;

// The closing date is an attribute of a native edition, independent of publication.
internal sealed record FilingClosure(DateOnly Date, string Precision, string Raw, string Locator);
