namespace Demotrack.Ingestion;

internal sealed record WikidataDate(string Value, string Precision, string Calendar);

internal sealed record WikidataReference(string Hash, IReadOnlyList<WikidataReferenceValue> Values);

internal sealed record WikidataReferenceValue(string Property, string Value);
