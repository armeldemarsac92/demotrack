import Link from "next/link";
import { notFound } from "next/navigation";
import { Pagination } from "@/components/directory";
import { Timeline } from "@/components/profile";
import { entityPath, getApi, readEntitySegment, readPage, type Paged, type Person, type Position, type Query, withQuery } from "@/lib/api";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Chronologie des fonctions" };

export default async function CareerPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const page = readPage(await searchParams);
  const endpoint = `/api/persons/${encodeURIComponent(id)}`;
  const [person, career] = await Promise.all([
    getApi<Person>(endpoint),
    getApi<Paged<Position>>(withQuery(`${endpoint}/career`, { page, pageSize: 24 })),
  ]);
  if (!person || !career) notFound();
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading"><h1>Chronologie des fonctions</h1></header>
      <Timeline positions={career.items} entity={person} />
      <Pagination result={career} path={`${entityPath(person)}/carriere`} query={{}} />
    </div>
  );
}
