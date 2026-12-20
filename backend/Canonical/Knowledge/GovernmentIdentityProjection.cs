using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class GovernmentIdentityProjection
{
    internal static async Task RecoverAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        if (await db.ExecuteScalarAsync<bool>(new CommandDefinition(
            "DELETE FROM operations.government_dossier_recovery WHERE pending RETURNING true", transaction: tx, cancellationToken: token)))
        {
            var (changed, holders) = await RefreshAsync(db, tx, null, "startup_recheck", token);
            if (changed || holders.Length > 0)
                await IdentityProjection.RecheckDependentLinksAsync(db, tx,
                    ProjectionChange.Anchors with { AffectedHolders = holders }, "rebuild_repair", token);
        }
        await tx.CommitAsync(token);
    }

    internal static async Task<(bool Changed, Guid[] ArchivedHolders)> RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange? change,
        string origin, CancellationToken token)
    {
        var (names, holders) = await new GovernmentIdentityDependencies(db, tx, token).LockAsync(change);
        if (names.Length == 0)
            return (false, holders);

        var repository = new GovernmentIdentityRepository(db, tx, token);

        var appointments = (await repository.ReadAppointmentsAsync(names)).Where(a => a.HasComparisonDate).ToArray();
        var cited = await repository.ReadPositionsAsync(appointments, "holder-reference");
        // A filing can corroborate an already identified nomination. Its date
        // must never choose between two articles of the cited act.
        var assignments = appointments.SelectMany(appointment => cited[appointment.Id]
            .Where(position => MatchesAssignment(appointment, position))
            .Select(position => (Appointment: appointment, Assignment: position)))
            .DistinctBy(pair => (pair.Appointment.Id, pair.Assignment.Id))
            .GroupBy(pair => (pair.Assignment.Id, pair.Appointment.TextId))
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .GroupBy(pair => pair.Appointment.Id)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        var dated = await repository.ReadPositionsAsync(assignments.Select(pair => pair.Appointment).DistinctBy(a => a.Id), "holder-day");

        var dossiers = assignments.SelectMany(pair => dated[pair.Appointment.Id]
                .Where(mandate => MatchesDeclaration(pair.Appointment, pair.Assignment, mandate))
                .Select(mandate => new Dossier(pair.Appointment, pair.Assignment, mandate,
                    pair.Appointment.References.Intersect(pair.Assignment.References, StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal).First())))
            .DistinctBy(dossier => (dossier.Appointment.Id, dossier.Assignment.Id, dossier.Mandate.Id, dossier.Mandate.FilingId))
            .ToArray();
        // Episodes retain all of their evidence. They only propose two
        // directed memberships, irrespective of how often each is attested.
        var directions = new IdentityDirections(dossiers.SelectMany(d => new[]
        {
            (d.Assignment.PersonId, d.Appointment.PersonId),
            (d.Assignment.PersonId, d.Mandate.PersonId)
        }).ToHashSet());
        var byAssignment = dossiers.ToLookup(d => d.Assignment.Id);
        var decisions = dossiers.Select(dossier =>
        {
            var (root, appointed, declarant) = dossier.Endpoints;
            var ambiguous = directions.Conflicts(root, appointed) || directions.Conflicts(root, declarant) ||
                byAssignment[dossier.Assignment.Id].Any(dossier.CompetesForAssignment);
            return new Decision(dossier, ambiguous ? "ambiguous" : "confirmed");
        });
        return (await repository.SaveAsync(decisions, names, origin), holders);
    }

    internal sealed record Appointment(long Id, Guid PersonId, long PersonProof, string NormalizedName,
        string Holder, string Role, string TextId, string ArticleId, DateOnly SignedOn, DateOnly PublishedOn,
        DateOnly? EffectiveOn, bool HeadsGovernment, Array? SilentActArticles, string Source, string Producer,
        string Digest, Array OfficialReferences)
    {
        internal DateOnly StartsOn => EffectiveOn ?? SignedOn;
        internal bool UsesSignature => EffectiveOn is null;
        internal bool HasComparisonDate => !UsesSignature || SilentActArticles is { Length: > 0 };
        internal string[] References => OfficialReferences.Cast<string>().ToArray();
    }

    internal sealed record Position(long AppointmentId, long Targets, long Id, Guid PersonId, long PersonProof,
        long OfficeProof, string Holder, string Role, string Office, string Source, Guid BatchId, string Producer, string Digest,
        string Assertion, string Kind, string Status, DateOnly? ObservedOn, DateOnly? EffectiveFrom, DateOnly? EffectiveTo,
        string? EffectiveFromPrecision, bool TemporalConflict, Array DocumentReferences, long? FilingId, string? FilingKind, string? FilingLocator,
        string? FilingProducer, string? FilingDigest)
    {
        internal IEnumerable<string> References => DocumentReferences.Cast<string>();
    }

    internal sealed record Dossier(Appointment Appointment, Position Assignment, Position Mandate, string OfficialReference)
    {
        internal (Guid CanonicalId, Guid AppointedId, Guid DeclarantId) Endpoints =>
            (Assignment.PersonId, Appointment.PersonId, Mandate.PersonId);

        // A filing cannot disambiguate the cited appointment. One edition
        // can carry several distinct filings for that same appointment.
        internal bool CompetesForAssignment(Dossier other) =>
            Appointment.Id != other.Appointment.Id ||
            Mandate.PersonId != other.Mandate.PersonId &&
            (Mandate.BatchId != other.Mandate.BatchId || Mandate.FilingId == other.Mandate.FilingId);
    }

    internal sealed record Decision(Dossier Dossier, string State);

    // Both positions must independently name the exact office. Compare the
    // institution to the other institution and the role to the typed appointment.
    private static bool SameHolderAndRole(Appointment appointment, Position position) =>
        appointment.Holder == position.Holder && appointment.Role == position.Role && !string.IsNullOrWhiteSpace(position.Office);

    private static bool MatchesAssignment(Appointment appointment, Position assignment) =>
        assignment.Targets <= 20 && assignment.Assertion == "official_record" && assignment.Kind == "administrative_assignment" &&
        assignment.Status == "observed_current" && !assignment.TemporalConflict &&
        assignment.ObservedOn >= appointment.StartsOn && assignment.ObservedOn >= appointment.PublishedOn &&
        (assignment.EffectiveFrom is null || assignment.EffectiveFrom == appointment.StartsOn &&
            assignment.EffectiveFromPrecision is null or "day") &&
        SameHolderAndRole(appointment, assignment) && appointment.References.Intersect(assignment.References, StringComparer.Ordinal).Any() &&
        assignment.PersonId != appointment.PersonId && Independent(appointment.Source, assignment.Source,
            appointment.Producer, assignment.Producer, appointment.Digest, assignment.Digest);

    private static bool MatchesDeclaration(Appointment appointment, Position assignment, Position mandate) =>
        mandate.Targets <= 20 && mandate.Assertion == "declaration" &&
        (mandate.Kind == "public_mandate" || appointment.HeadsGovernment && mandate.Kind == "professional") &&
        !mandate.TemporalConflict && mandate.EffectiveFromPrecision == "day" && mandate.EffectiveFrom == appointment.StartsOn &&
        (mandate.EffectiveTo is null || mandate.EffectiveTo >= assignment.ObservedOn) &&
        mandate.FilingId is not null && mandate.FilingKind is "DI" or "DIA" && !string.IsNullOrWhiteSpace(mandate.FilingLocator) &&
        SameHolderAndRole(appointment, mandate) && mandate.Office == assignment.Office &&
        mandate.PersonId != assignment.PersonId && mandate.PersonId != appointment.PersonId &&
        Independent(appointment.Source, mandate.Source, appointment.Producer, mandate.Producer, appointment.Digest, mandate.Digest) &&
        Independent(assignment.Source, mandate.Source, assignment.Producer, mandate.Producer, assignment.Digest, mandate.Digest) &&
        Independent(appointment.Source, mandate.Source, appointment.Producer, mandate.FilingProducer, appointment.Digest, mandate.FilingDigest) &&
        Independent(assignment.Source, mandate.Source, assignment.Producer, mandate.FilingProducer, assignment.Digest, mandate.FilingDigest);

    private static bool Independent(string firstSource, string secondSource, string firstProducer, string? secondProducer,
        string firstDigest, string? secondDigest) => firstSource != secondSource &&
        !string.IsNullOrWhiteSpace(firstProducer) && !string.IsNullOrWhiteSpace(secondProducer) && firstProducer != secondProducer &&
        !string.IsNullOrWhiteSpace(firstDigest) && !string.IsNullOrWhiteSpace(secondDigest) && firstDigest != secondDigest;
}
