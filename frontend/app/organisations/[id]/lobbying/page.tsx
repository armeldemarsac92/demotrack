import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { Megaphone } from "lucide-react";
import { FilesRead } from "@/components/files";
import { Pager, Roles } from "@/components/lists";
import { Clients, LobbyMeans, LobbyRows, LobbyYears } from "@/components/lobbying";
import { isId, readCore, type Lobbies } from "@/lib/core";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<{ page?: string | string[]; role?: string | string[] }> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,3}$/.test(String(query.page)) ? Number(query.page) : 1;
  const role = query.role === "client" ? "client" : "déclarant";
  const lobbies = isId(id) ? await readCore<Lobbies>(`organismes/${id}/lobbying?role=${encodeURIComponent(role)}&page=${page}&limite=${SIZE}`) : null;
  if (!lobbies) notFound();
  // Une ancienne adresse, ou un organisme sans action déclarée.
  if (lobbies.declared + lobbies.served + lobbies.means.length === 0) redirect(`/organisations/${id}`);
  return { id, page, role, lobbies };
}

export async function generateMetadata(props: Props) {
  return { title: `Lobbying : ${(await read(props)).lobbies.name}`, robots: { index: false } };
}

export default async function LobbyingPage(props: Props) {
  const { id, page, role, lobbies } = await read(props);
  const href = (to: number, as: string = role) => `/organisations/${id}/lobbying?role=${encodeURIComponent(as)}&page=${to}`;

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Megaphone size={18} aria-hidden="true" /> Actions de lobbying</div>
        <h1>{lobbies.name}</h1>
        <p>Déclarées au répertoire de la HATVP, pour l’année en cours et les cinq précédentes. <Link className="text-link" href={`/organisations/${id}`} prefetch={false}>Voir la fiche</Link></p>
      </header>
      <Roles roles={[["déclarant", "Déclarées", lobbies.declared], ["client", "Menées pour cet organisme", lobbies.served]]} role={role} href={href} />
      {lobbies.years.length > 0 && <LobbyYears years={lobbies.years} />}
      {role === "déclarant" && <LobbyMeans means={lobbies.means} />}
      {role === "déclarant" && <Clients clients={lobbies.clients} />}
      {lobbies.items.length > 0 ? <LobbyRows items={lobbies.items} /> : <p className="empty">Aucune action dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil((role === "client" ? lobbies.served : lobbies.declared) / SIZE)} href={href} />
      <FilesRead files={lobbies.files} />
    </div>
  );
}
