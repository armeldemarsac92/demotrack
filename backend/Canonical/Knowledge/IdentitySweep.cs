namespace Demotrack.Canonical.Knowledge;

// A manual command uses the same units as the worker with a private cursor.
internal sealed class IdentitySweep
{
    internal const string Declarations = "Declarations";
    internal const string Identifiers = "Identifiers";
    internal const string Assignments = "Assignments";
    internal const string Holders = "Holders";
    internal const string Careers = "Careers";
    private const int PageSize = 100;

    public DateTime StartedAt { get; init; } = DateTime.UtcNow;
    public long Inputs { get; init; }
    public bool LocalProofs { get; init; }
    public string Phase { get; set; } = Declarations;
    public string? LastKey { get; set; }
    public bool Changed { get; set; }
    public int ProviderSources { get; set; }
    public int Offices { get; set; }
    public int HolderNames { get; set; }

    internal async Task<bool> AdvanceAsync(IdentityReconciliationRepository repository)
    {
        // Keep all competing proposals for one key in the same transaction.
        var page = await repository.KeysAsync(this, PageSize + 1);
        var more = page.Length > PageSize;
        var keys = more ? page[..PageSize] : page;
        string? next;
        switch (Phase)
        {
            case Declarations:
                if (keys.Length > 0)
                    await repository.RecheckDeclarationsAsync(keys);
                next = LocalProofs ? null : Identifiers;
                break;
            case Identifiers:
                if (LastKey is null)
                    ProviderSources = await repository.ProviderSourcesAsync();
                if (keys.Length > 0)
                    await repository.ReconcileReferencesAsync(keys);
                next = Assignments;
                break;
            case Assignments:
                if (keys.Length > 0)
                    await repository.RecheckAssignmentsAsync(keys);
                Offices += keys.Length;
                next = Holders;
                break;
            case Holders:
                if (keys.Length > 0)
                    await repository.RecheckHoldersAsync(keys);
                HolderNames += keys.Length;
                next = Careers;
                break;
            case Careers:
                if (keys.Length > 0)
                    await repository.RecheckCareersAsync(keys);
                next = null;
                break;
            default:
                throw new InvalidOperationException("Étape de réexamen des identités inconnue.");
        }

        LastKey = more ? keys[^1] : null;
        if (!more && next is not null)
            Phase = next;
        return more || next is not null;
    }
}
