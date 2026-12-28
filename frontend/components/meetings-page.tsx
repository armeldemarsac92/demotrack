import Link from "next/link";
import { notFound } from "next/navigation";
import { Handshake } from "lucide-react";
import { FilesRead } from "@/components/files";
import { Pager } from "@/components/lists";
import { MeetingRows, natures, type Nature } from "@/components/meetings";
import { isId, readCore, type Meetings } from "@/lib/core";

export type MeetingsProps = { params: Promise<{ kind: string; id: string }>; searchParams: Promise<{ page?: string | string[] }> };

const SIZE = 50;

async function read({ params, searchParams }: MeetingsProps, nature: Nature) {
  const [{ kind, id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,3}$/.test(String(query.page)) ? Number(query.page) : 1;
  const meetings = isId(id) && ["personnes", "organismes"].includes(kind) ? await readCore<Meetings>(`${kind}/${id}/${nature}?page=${page}&limite=${SIZE}`) : null;
  if (!meetings) notFound();
  return { kind, id: id.toLowerCase(), page, meetings };
}

export async function describe(props: MeetingsProps, nature: Nature) {
  return { title: `${{ auditions: "Auditions", rencontres: "Rencontres", agendas: "Agendas publics", contacts: "Rencontres et lobbying" }[nature]} : ${(await read(props, nature)).meetings.name}`, robots: { index: false } };
}

export async function MeetingsPage({ props, nature }: { props: MeetingsProps; nature: Nature }) {
  const { kind, id, page, meetings } = await read(props, nature);
  const words = natures[nature];
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Handshake size={18} aria-hidden="true" /> {words.title}</div>
        <h1>{meetings.name}</h1>
        {nature === "contacts" ? <>
          <p>Ces faits sont côte à côte, dans l’ordre des dates. Leur proximité ne prouve aucun lien entre eux. <Link className="text-link" href={`/${kind === "personnes" ? "personnes" : "organisations"}/${id}`} prefetch={false}>Voir la fiche</Link></p>
          <p className="note">{kind === "personnes" ? "Le répertoire du lobbying ne nomme aucun responsable public. Ses actions ne figurent donc que sur les fiches d’organismes." : "Une action de lobbying est déclarée pour un exercice entier, placé ici à son premier jour. Elle vise des catégories de responsables, jamais une personne."}</p>
        </> : <p>{nature === "agendas" ? "Publiés" : "Publiées"} {words.source}. <Link className="text-link" href={`/${kind === "personnes" ? "personnes" : "organisations"}/${id}`} prefetch={false}>Voir la fiche</Link></p>}
      </header>
      {meetings.items.length > 0 ? <MeetingRows items={meetings.items} about={id} nature={nature} /> : <p className="empty">{nature === "agendas" || nature === "contacts" ? "Aucun" : "Aucune"} {words.one} dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil(meetings.total / SIZE)} href={(to) => `/${nature}/${kind}/${id}?page=${to}`} />
      <FilesRead files={meetings.files} />
    </div>
  );
}
