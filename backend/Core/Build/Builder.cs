using Dapper;
using Demotrack.Core.Collect;
using Npgsql;

namespace Demotrack.Core.Build;

internal sealed class BuildInProgressException() : Exception("Un calcul est déjà en cours. Attendre sa fin avant d'en lancer un autre.");

internal sealed class BuildBlockedException(string[] problems) : Exception(string.Join(" ", problems));

// Recalcule tout dans un schéma neuf, puis le met en ligne d'un bloc. En cas d'échec, la version en ligne ne change pas.
internal sealed class Builder(NpgsqlDataSource database, FileStore files, TimeProvider clock)
{
    private const string Next = "next";
    private const string Previous = "previous";
    private const long Lock = 7_310_347;

    // Appelé au début de chaque étape.
    internal Action<string> Step { get; init; } = _ => { };

    // Le rapport du calcul, écrit avant de publier ou de bloquer.
    internal Action<string> Report { get; init; } = _ => { };

    // Les paires tranchées à la main, quand le fichier est là.
    internal string? Pairs { get; init; }
    internal string? Checked { get; init; }

    // Les nominations relevées à la main, quand le fichier est là.
    internal string? Expected { get; init; }

    // force : motif pour publier malgré une mesure dégradée. Il est enregistré avec le calcul.
    internal async Task<long> RunAsync(CancellationToken token, string? force = null)
    {
        var started = clock.GetUtcNow();
        await using var db = await database.OpenConnectionAsync(token);
        await using var held = await SessionLock.TakeAsync(db, Lock, token) ?? throw new BuildInProgressException();
        var id = await db.ExecuteScalarAsync<long>(new CommandDefinition("""
            UPDATE core.build SET state = 'échoué', message = 'Calcul interrompu.' WHERE state = 'en cours';
            INSERT INTO core.build (started_at, state) VALUES (@now, 'en cours') RETURNING id
            """, new { now = started }, cancellationToken: token));
        try
        {
            var (precision, lookup, confirmed) = await ComputeAsync(db, id, token);
            Step("mesurer");
            var previous = Measures.FromJson(await db.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT measures::text FROM core.build WHERE state = 'publié'", cancellationToken: token)));
            var measures = await Measures.TakeAsync(db, Next, precision, token) with
            {
                Names = lookup,
                Confirmed = confirmed,
                Manual = Pairs is null ? null : await Golden.TakeAsync(db, Next, Pairs, token),
                Attached = Checked is null ? null : await Attachments.TakeAsync(db, Next, Checked, token),
                Appointments = Expected is null ? null : await Appointments.TakeAsync(db, Expected, token)
            };
            await db.ExecuteAsync(new CommandDefinition("UPDATE core.build SET measures = @measures::jsonb WHERE id = @id",
                new { id, measures = measures.ToJson() }, cancellationToken: token));
            Report(measures.Report(previous, clock.GetUtcNow() - started));
            var problems = measures.Problems(previous);
            if (problems.Length > 0 && force is null)
                throw new BuildBlockedException(problems);

            Step("publier");
            await using var transaction = await db.BeginTransactionAsync(token);
            // Un retrait a pu arriver pendant le calcul.
            await Withdrawals.LockAsync(db, transaction, token);
            await Withdrawals.PurgeBuiltAsync(db, transaction, Next, token);
            // Une activité corrigée remplace la précédente et tout ce qui s'y rattache. L'ancienne part quand la version en ligne, bientôt la précédente, ne la montre plus.
            // Ce travail passe avant les renommages : le site n'attend pas pendant qu'il dure.
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE core.participation SET until_build = @id WHERE activity_id IN (SELECT id FROM replaced WHERE NOT kept);
                UPDATE core.activity SET until_build = @id WHERE id IN (SELECT id FROM replaced WHERE NOT kept);
                CREATE TEMP TABLE gone ON COMMIT DROP AS SELECT id FROM core.activity WHERE until_build <= (SELECT id FROM core.build WHERE state = 'publié');
                ANALYZE gone;
                DELETE FROM core.participation WHERE activity_id IN (SELECT id FROM gone);
                UPDATE core.activity SET parent_id = NULL WHERE parent_id IN (SELECT id FROM gone);
                DELETE FROM core.activity WHERE id IN (SELECT id FROM gone);
                """, new { id }, transaction, commandTimeout: 0, cancellationToken: token));
            await db.ExecuteAsync(new CommandDefinition($"""
                DROP SCHEMA IF EXISTS {Previous} CASCADE;
                ALTER SCHEMA {Database.Live} RENAME TO {Previous};
                ALTER SCHEMA {Next} RENAME TO {Database.Live};
                UPDATE core.build SET state = CASE state WHEN 'publié' THEN 'précédent' ELSE 'remplacé' END WHERE state IN ('publié', 'précédent');
                UPDATE core.build SET state = 'publié', finished_at = @now, message = @message WHERE id = @id;
                """, new { id, now = clock.GetUtcNow(), message = problems.Length == 0 ? null : $"Publication forcée : {force} ({string.Join(" ", problems)})" },
                transaction, cancellationToken: token));
            await transaction.CommitAsync(token);
            return id;
        }
        catch (Exception failure)
        {
            // La connexion peut être perdue ou annulée : noter l'échec sur une autre.
            await using var other = await database.OpenConnectionAsync(CancellationToken.None);
            await other.ExecuteAsync("UPDATE core.build SET state = @state, finished_at = @now, message = @message WHERE id = @id",
                new { id, state = failure is BuildBlockedException ? "bloqué" : "échoué", now = clock.GetUtcNow(), message = failure.Message });
            throw;
        }
    }

    // Remet en ligne la version précédente. Une seconde fois, revient à la plus récente.
    internal async Task RestoreAsync(CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var held = await SessionLock.TakeAsync(db, Lock, token) ?? throw new BuildInProgressException();
        await using var transaction = await db.BeginTransactionAsync(token);
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT to_regnamespace(@Previous) IS NOT NULL",
            new { Previous }, transaction, cancellationToken: token)))
            throw new InvalidOperationException("Aucune version précédente à remettre en ligne.");
        await Withdrawals.LockAsync(db, transaction, token);
        await Withdrawals.PurgeBuiltAsync(db, transaction, Previous, token);
        await db.ExecuteAsync(new CommandDefinition($"""
            DROP SCHEMA IF EXISTS {Next} CASCADE;
            ALTER SCHEMA {Database.Live} RENAME TO {Next};
            ALTER SCHEMA {Previous} RENAME TO {Database.Live};
            ALTER SCHEMA {Next} RENAME TO {Previous};
            UPDATE core.build SET state = CASE state WHEN 'publié' THEN 'précédent' ELSE 'publié' END WHERE state IN ('publié', 'précédent');
            """, transaction: transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    internal static async Task<bool> IsRunningAsync(NpgsqlConnection db, CancellationToken token) =>
        !await db.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(@Lock) AND pg_advisory_unlock(@Lock)", new { Lock }, cancellationToken: token));

    // Rend la précision mesurée du rapprochement, quand le répertoire est là, et la part de noms d'organismes identifiés.
    private async Task<(Precision?, Lookup, long)> ComputeAsync(NpgsqlConnection db, long id, CancellationToken token)
    {
        Step("lire");
        var inputs = await Inputs.LoadAsync(db, token);
        await using var transaction = await db.BeginTransactionAsync(token);
        await db.ExecuteAsync(new CommandDefinition($"DROP SCHEMA IF EXISTS {Next} CASCADE", transaction: transaction, cancellationToken: token));
        await Database.CreateRebuiltAsync(db, transaction, Next, token);
        var overrides = await Overrides.LoadAsync(db, token);

        Step("personnes");
        var population = await Rarity.LoadAsync(db, files, token);
        var rarity = new Rarity(population);
        var candidates = Candidate.Prepare(inputs);
        var followers = Registry.Sources.Where(s => !s.CreatesPeople).Select(s => s.Name).ToHashSet();
        (inputs, var matching) = Followed.Only(inputs, Matcher.Run(candidates, rarity.Of, overrides), followers);
        var computation = new Computation(db, transaction, Next, inputs, overrides, token);
        var people = await computation.PeopleAsync(matching);
        Step("organismes");
        var organizations = await computation.OrganizationsAsync();
        Step("épisodes");
        var episodes = await computation.EpisodesAsync(candidates, people, organizations);
        Step("liens");
        var renamings = await computation.LinksAsync(organizations, episodes);
        Step("activités partagées");
        await computation.ActivitiesAsync(id);
        Step("passages");
        await computation.PassagesAsync();
        Step("recherche");
        await computation.SearchAsync(people, organizations, episodes, renamings);
        await transaction.CommitAsync(token);

        Step("précision");
        return (Precision.Measure(population, rarity), OrganizationCard.Count(organizations.Cards), episodes.Count(e => e.Proofs.Any(p => p.Fact.Kind == Notices.Kind)));
    }
}
