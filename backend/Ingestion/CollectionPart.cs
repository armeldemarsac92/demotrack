namespace Demotrack.Ingestion;

// A response envelope was accepted. An exception while fetching or decoding
// a subsequent envelope remains a failure of that request, never a missing item.
internal sealed record CollectionPart<T>(IReadOnlyList<T> Items, IReadOnlyList<InvalidDataException> Errors);
