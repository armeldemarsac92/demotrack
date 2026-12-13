using System.Security.Cryptography;

namespace Demotrack.Canonical.Messaging;

public sealed record ObservationBatchAccepted(Guid EventId, Guid ImportId, string Source, long Revision, int ContractVersion)
{
    public const int CurrentVersion = 1;
    internal const string EventType = "observation_batch_accepted";
    internal const string GenerationHeader = "Demotrack-Projection-Generation";

    public static ObservationBatchAccepted Create(Guid importId, string source, long revision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        if (importId == Guid.Empty)
            throw new ArgumentException("The import ID must be set.", nameof(importId));

        var eventNamespace = "demotrack.observation-batch.v1:"u8;
        Span<byte> identity = stackalloc byte[eventNamespace.Length + 16];
        eventNamespace.CopyTo(identity);
        importId.TryWriteBytes(identity[eventNamespace.Length..], bigEndian: true, out _);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(identity, digest);
        digest[6] = (byte)((digest[6] & 0x0F) | 0x80);
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
        return new ObservationBatchAccepted(new Guid(digest[..16], bigEndian: true), importId, source, revision, CurrentVersion);
    }
}
