import Link from "next/link";
import { notFound } from "next/navigation";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { VotePageRestart, VotePosition } from "@/components/parliament-votes";
import { entityPath, getApi, isCanonicalEntityId, readEntitySegment, readPage, type Paged, type Query, type Vote, withQuery } from "@/lib/api";
import { canonicalVote, hasParliamentCursor, incompleteParliamentLink, isVoteSource, readParliamentVotes, voteChambers } from "@/lib/canonical-parliament";
import { formatDate } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Votes nominatifs" };

export default async function VotesPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const profile = await readProfileEntity(id, "person", "canonical");
  if (!profile) notFound();
  const person = profile.canonical ?? profile.legacy;
  const profilePath = entityPath({ id, kind: "person" });
  const path = `${profilePath}/votes`;
  const query = await searchParams;
  const numbered = !isCanonicalEntityId(id) && !hasParliamentCursor(query);
  const canonical = profile.canonical && await readParliamentVotes(
    `/api/canonical/entities/${encodeURIComponent(person.id)}/votes`, numbered ? { page: "1", ...query } : query, true,
  );
  const incomplete = profile.legacy && hasParliamentCursor(query);
  const historical = profile.legacy && !incomplete && await getApi<Paged<Vote>>(withQuery(`${legacyProfileEndpoint(id, "person")}/votes`, {
    page: readPage(query), pageSize: 24,
  }));
  if (canonical === null || historical === null) notFound();
  const restart = canonical?.restart ?? (incomplete ? incompleteParliamentLink : undefined);

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath}>{person.name}</Link>
      <header className="page-heading">
        <h1>Votes nominatifs</h1>
        <p>Les positions affichées sont celles publiées pour cette personne dans les scrutins disponibles.</p>
      </header>
      {restart ? <VotePageRestart message={restart} path={path} /> : <>
        <VoteRows items={canonical?.items.map(canonicalVote) ?? (historical ? historical.items : [])} />
        {historical && <Pagination result={historical} path={path} query={{}} />}
        {canonical && (canonical.numberedPage ?
          <Pagination result={{ page: canonical.numberedPage, hasMore: canonical.next !== null }} path={path} query={{}} /> :
          <CursorPagination path={path} after={canonical.after} next={canonical.next} edition={canonical.edition} />)}
      </>}
    </div>
  );
}

function VoteRows({ items }: { items: (Vote & { ballotHref?: string; chamber?: string })[] }) {
  if (items.length === 0) return <Empty>Aucune position publiée sur cette page.</Empty>;
  return (
    <ol className="timeline">
      {items.map((vote) => {
        const source = vote.id.split(":", 1)[0];
        const chamber = vote.chamber ?? (isVoteSource(source) ? voteChambers[source] : undefined);
        return (
          <li key={vote.id}>
            <VotePosition vote={vote}>
              <h2>{vote.ballotHref ? <Link className="text-link" href={vote.ballotHref} prefetch={false}>{vote.title}</Link> : vote.title}</h2>
              <p>{chamber && `${chamber} · `}Scrutin {vote.number} · {formatDate(vote.date)}</p>
            </VotePosition>
          </li>
        );
      })}
    </ol>
  );
}
