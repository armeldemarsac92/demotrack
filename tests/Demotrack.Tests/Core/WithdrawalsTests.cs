using Dapper;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class WithdrawalsTests
{
    private const string Content = "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;;Chef;Service B;2019";

    [Fact]
    public async Task AWithdrawnRecordDisappearsAtOnceAndNeverComesBack()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), Content);
        await fixture.BuildAsync();
        await fixture.BuildAsync();

        await WithdrawAsync(fixture, "1");
        Assert.Equal(["Jean Exemple"], await NamesAsync(fixture));

        // Ni au calcul suivant, ni à la relecture d'une nouvelle édition, ni en revenant à la version précédente.
        await fixture.BuildAsync();
        Assert.Equal(["Jean Exemple"], await NamesAsync(fixture));
        await new Builder(fixture.Database.Source, fixture.Files, fixture.Clock).RestoreAsync(default);
        Assert.Equal(["Jean Exemple"], await NamesAsync(fixture));
        await fixture.DeliverAsync("essai", new(2026, 12, 8), Content + "\n3;Sam;Test;;Chef;Service C;2018");
        await fixture.BuildAsync();
        Assert.Equal(["Jean Exemple", "Sam Test"], await NamesAsync(fixture));
        Assert.Empty(await fixture.ReadAsync<string>("SELECT record_key FROM core.participation WHERE record_key = '1'"));
    }

    [Fact]
    public async Task AWithdrawnFunctionIsNoLongerSearchableOnACardThatRemains()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1;ALIX;FICTIVE;P1;Directrice;Service A;2020\n2;Alix;Fictive;P1;Cheffe;Service B;2019");
        await fixture.BuildAsync();
        await WithdrawAsync(fixture, "1");
        Assert.Equal(["ALIX FICTIVE", "Cheffe, Service B"], (await fixture.ReadAsync<string>("SELECT text FROM live.search_entry WHERE kind = 'personne'")).Order());
    }

    [Fact]
    public async Task AWithdrawalDuringABuildIsApplied()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), Content);
        await new Builder(fixture.Database.Source, fixture.Files, fixture.Clock)
        {
            Step = step => { if (step == "publier") WithdrawAsync(fixture, "1").GetAwaiter().GetResult(); }
        }.RunAsync(default);
        Assert.Equal(["Jean Exemple"], await NamesAsync(fixture));
    }

    [Fact]
    public async Task AKeyAlsoWithdrawsItsSubKeysButNotItsNeighbours()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1:a;Alix;Fictive;;Chef;Service A;2020\n1:b;Sam;Test;;Chef;Service A;2020\n10;Jean;Exemple;;Chef;Service B;2019");
        await fixture.BuildAsync();
        await WithdrawAsync(fixture, "1");
        Assert.Equal(["Jean Exemple"], await NamesAsync(fixture));
    }

    [Fact]
    public async Task AHomonymLinkFallsWithAnyMentionThatSupportsIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO live.person (id, name, given_names, family_name, level) SELECT p, 'Anne Martin', 'Anne', 'Martin', 'établi' FROM unnest(@people) p;
                INSERT INTO live.person_member (mention_id, source, record_key, person_id, level, reasons) VALUES
                    (gen_random_uuid(), 'a', '1', @first, 'établi', '{}'), (gen_random_uuid(), 'a', '2', @first, 'établi', '{}'),
                    (gen_random_uuid(), 'a', '3', @second, 'établi', '{}'), (gen_random_uuid(), 'a', '4', @third, 'établi', '{}');
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, score) VALUES
                    (gen_random_uuid(), 'homonyme possible', 'personne', @first, 'personne', @second, 1),
                    (gen_random_uuid(), 'homonyme possible', 'personne', @second, 'personne', @third, 2);
                """, new { people = new[] { new Guid(1, 0, 0, new byte[8]), new Guid(2, 0, 0, new byte[8]), new Guid(3, 0, 0, new byte[8]) },
                    first = new Guid(1, 0, 0, new byte[8]), second = new Guid(2, 0, 0, new byte[8]), third = new Guid(3, 0, 0, new byte[8]) });

        await WithdrawAsync(fixture, "1", "a");
        Assert.Equal(["2"], await fixture.ReadAsync<string>("SELECT score::text FROM live.edge"));
        Assert.Equal(3, (await NamesAsync(fixture)).Length);
    }

    [Fact]
    public async Task AFactWithAnotherProofStaysWithThatProof()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO live.person (id, name, given_names, family_name, level) VALUES (@person, 'Alix Fictive', 'Alix', 'Fictive', 'établi');
                INSERT INTO live.person_member (mention_id, source, record_key, person_id, level, reasons)
                VALUES (gen_random_uuid(), 'a', 'p1', @person, 'établi', '{}');
                INSERT INTO live.episode (id, person_id, kind, title, first_seen, last_seen, level) VALUES
                    (@both, @person, 'fonction', 'Directrice', '2026-01-01', '2026-01-01', 'établi'),
                    (@alone, @person, 'fonction', 'Cheffe', '2026-01-01', '2026-01-01', 'établi');
                INSERT INTO live.episode_evidence (episode_id, claim_id, source, record_key, document_id, locator, excerpt, proves, level)
                SELECT e, gen_random_uuid(), s, k, gen_random_uuid(), '', '', '{fonction}', 'établi' FROM (VALUES (@both, 'a', '1'), (@both, 'b', '9'), (@alone, 'a', '1')) v (e, s, k);
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, episode_id)
                VALUES (gen_random_uuid(), 'fonction', 'personne', @person, 'organisme', gen_random_uuid(), @alone);
                """, new { person = Guid.NewGuid(), both = Guid.NewGuid(), alone = Guid.NewGuid() });

        await Withdrawals.WithdrawAsync(fixture.Database.Source, "a", "1", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Equal(["Directrice b 9"], await fixture.ReadAsync<string>(
            "SELECT title || ' ' || v.source || ' ' || v.record_key FROM live.episode e JOIN live.episode_evidence v ON v.episode_id = e.id"));
        Assert.Equal(new[] { 1 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.episode"));
        Assert.Equal(new[] { 0 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.edge"));
    }

    private static Task<int> WithdrawAsync(Fixture fixture, string key, string source = "essai") =>
        Withdrawals.WithdrawAsync(fixture.Database.Source, source, key, "Demande reçue.", fixture.Clock.Now, default);
    private static Task<string[]> NamesAsync(Fixture fixture) => fixture.ReadAsync<string>("SELECT name FROM live.person ORDER BY 1");
}
