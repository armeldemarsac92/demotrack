import Link from "next/link";
import { notFound } from "next/navigation";
import { Handshake } from "lucide-react";
import { FilesRead } from "@/components/files";
import { Pager } from "@/components/lists";
import { MeetingRows } from "@/components/meetings";
import { isId, readCore, type Meetings } from "@/lib/core";

type Props = { params: Promise<{ kind: string; id: string }>; searchParams: Promise<{ page?: string | string[] }> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ kind, id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,3}$/.test(String(query.page)) ? Number(query.page) : 1;
  const meetings = isId(id) && ["personnes", "organismes"].includes(kind) ? await readCore<Meetings>(`${kind}/${id}/rencontres?page=${page}&limite=${SIZE}`) : null;
  if (!meetings) notFound();
  return { kind, id: id.toLowerCase(), page, meetings };
}

export async function generateMetadata(props: Props) {
  return { title: `Rencontres : ${(await read(props)).meetings.name}`, robots: { index: false } };
}

export default async function MeetingsPage(props: Props) {
  const { kind, id, page, meetings } = await read(props);
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Handshake size={18} aria-hidden="true" /> Rencontres à la Commission européenne</div>
        <h1>{meetings.name}</h1>
        <p>Publiées par la Commission, avec un organisme français inscrit au registre de transparence. <Link className="text-link" href={`/${kind === "personnes" ? "personnes" : "organisations"}/${id}`} prefetch={false}>Voir la fiche</Link></p>
      </header>
      {meetings.items.length > 0 ? <MeetingRows items={meetings.items} about={id} /> : <p className="empty">Aucune rencontre dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil(meetings.total / SIZE)} href={(to) => `/rencontres/${kind}/${id}?page=${to}`} />
      <FilesRead files={meetings.files} />
    </div>
  );
}
