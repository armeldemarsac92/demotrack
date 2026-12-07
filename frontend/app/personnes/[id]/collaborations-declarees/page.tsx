import Link from "next/link";
import { notFound } from "next/navigation";
import { DeclaredCollaborationPages, DeclaredCollaborations } from "@/components/declared-collaborations";
import { entityPath, readParam, type Query } from "@/lib/api";
import { readDeclaredCollaborations } from "@/lib/canonical-declared-collaborations";
import { canonicalCursor, isCanonicalEntityId, readCanonicalEntity } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Collaborations déclarées" };

export default async function DeclaredCollaborationsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const after = canonicalCursor(readParam(query, "after"));
  const [person, collaborations] = await Promise.all([readCanonicalEntity(id), readDeclaredCollaborations(id, after)]);
  if (person?.kind !== "person" || !collaborations) notFound();
  const profile = entityPath(person);
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profile}>{person.name}</Link>
      <header className="page-heading">
        <h1>Collaborations déclarées</h1>
        <p>Ces emplois figurent dans les déclarations d’intérêts publiées par la HATVP. Les mandats de l’Assemblée nationale et du Sénat permettent de vérifier l’identité du parlementaire cité et la période.</p>
      </header>
      <DeclaredCollaborations items={collaborations.items} showEmployer={false} />
      <DeclaredCollaborationPages path={`${profile}/collaborations-declarees`} after={after} next={collaborations.next} />
    </div>
  );
}
