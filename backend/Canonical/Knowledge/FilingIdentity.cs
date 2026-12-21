using System.Text;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Establish authorship of a versioned declaration through a public register.
// The directory binds an identifier to a dossier. Only the individual
// statement binds the dossier to a particular edition of the declaration.
internal sealed class FilingIdentity(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Witness(
        Guid CanonicalId, Guid AliasId, long RegistrationId, long AuthorId, long DeclarationId,
        string ReferenceId, long IndexDocumentId, long StatementDocumentId, bool IsPrimary,
        bool HasMandate, string? ProfileUrl, string DossierUrl, string RegisteredName, string DeclaredName,
        string RegisterAuthority, string FilingAuthority, bool DistinctDocuments, string? ProfileAuthority = null)
    {
        // An unqualified historical referral cannot corroborate any dossier.
        // Another issuer's referral neither confirms nor contradicts this one.
        public bool AcceptsDossier => ProfileUrl is null || ProfileAuthority is not null
            && (ProfileAuthority != FilingAuthority || ProfileUrl == DossierUrl);
    }

    internal sealed record Decision(Witness Proof, string State);

    private readonly FilingIdentityRepository repository = new(db, tx, token);

    internal async Task RefreshAsync(ProjectionChange change, string origin)
    {
        if (await repository.HasAffectedEvidenceAsync(change))
            await RecheckAsync(origin);
    }

    internal async Task RecheckAsync(string origin, Guid[]? aliases = null)
    {
        if (aliases is { Length: 0 })
            return;

        await repository.LockAsync();
        var context = await repository.DeliveryAsync(aliases is null);
        var collectedBy = context.Origin;
        if (origin is "manual_import" or "scheduled_collection")
        {
            collectedBy = origin;
            origin = origin == "manual_import" ? "manual_proof_publication" : "deferred_recheck";
        }

        var witnesses = await repository.WitnessesAsync(aliases);
        var decisions = Decide(witnesses);
        await repository.RecordAsync(decisions, aliases, origin, collectedBy);
        if (context.Pending is not null)
            await repository.AcknowledgeAsync(context.Pending);
    }

    internal static Decision[] Decide(IEnumerable<Witness> witnesses)
    {
        var decisions = new List<Decision>();
        foreach (var author in witnesses.GroupBy(w => w.AliasId))
        {
            // Prefer a register over its reproductions before checking the
            // profile. A conflicting primary cannot be bypassed with a copy.
            var registrations = author.GroupBy(w => (w.IndexDocumentId, w.ReferenceId, w.DeclarationId))
                .SelectMany(group => group.Any(w => w.IsPrimary) ? group.Where(w => w.IsPrimary) : group)
                .ToArray();

            // A name or profile cannot settle a dispute about who owns an ID.
            var unique = registrations.Select(w => (w.RegistrationId, w.AuthorId)).Distinct().Take(2).Count() == 1;
            foreach (var proof in registrations.Where(w => w.HasMandate && w.DistinctDocuments && w.CanonicalId != w.AliasId
                         && w.RegisterAuthority != w.FilingAuthority
                         && w.AcceptsDossier
                         && NamesAgree(w.RegisteredName, w.DeclaredName)))
                decisions.Add(new Decision(proof, unique ? "confirmed" : "ambiguous"));
        }
        return decisions.ToArray();
    }

    // A copy may omit a printed accent. It cannot change a letter, add an
    // accent or borrow a spelling suggested by the name-only audit.
    internal static bool NamesAgree(string registered, string declared)
    {
        var original = registered.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var copy = declared.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        if (copy.Length == 0)
            return false;

        var offset = 0;
        foreach (var ch in original)
        {
            if (offset < copy.Length && ch == copy[offset])
                offset++;
            else if (ch is < '\u0300' or > '\u036f')
                return false;
        }
        return offset == copy.Length;
    }
}
