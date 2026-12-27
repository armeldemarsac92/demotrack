import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowUpRight } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager, Roles } from "@/components/lists";
import { capital, isId, readCore, showDate, type Questions } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;
const WAITING = "attente";
const EUROPEAN = "parlement-europeen-questions";

async function read({ params, searchParams }: Props) {
  const [{ id }, asked] = await Promise.all([params, searchParams]);
  const filters = { ...readFilters(asked), role: asked.role === WAITING ? WAITING : "toutes" };
  const { role, ...sought } = filters;
  const questions = isId(id) ? await readCore<Questions>(`personnes/${id}/questions?${query({ ...sought, attente: String(role === WAITING), limite: SIZE })}`) : null;
  if (!questions) notFound();
  if (questions.files.length === 0) redirect(`/personnes/${id}`);
  return { id, filters, questions };
}

export async function generateMetadata(props: Props) {
  return { title: `Questions de ${(await read(props)).questions.name}`, robots: { index: false } };
}

// « Réponse en 42 jours », « Sans réponse depuis 90 jours ».
function outcome({ status, waiting, days, closed }: Questions["items"][number]) {
  const lasted = days !== null && `${days.toLocaleString("fr-FR")} jour${days > 1 ? "s" : ""}`;
  if (waiting) return lasted ? `Sans réponse depuis ${lasted}` : "Sans réponse";
  if (status === "Avec réponse" && closed) return `Réponse le ${showDate(closed)}${days ? `, après ${lasted}` : ""}`;
  return [status, closed && showDate(closed)].filter(Boolean).join(", le ");
}

export default async function QuestionsPage(props: Props) {
  const { id, filters, questions } = await read(props);
  const { role, page, ...sought } = filters;
  const base = `/personnes/${id}/questions`;
  const european = questions.files.some((read) => read.source === EUROPEAN);
  const national = questions.files.some((read) => read.source !== EUROPEAN);
  const href = (to: number, as: string = role) => `${base}?${query({ ...sought, role: as, page: to })}`;

  return (
    <section className="narrow" aria-labelledby="questions">
      <h2 id="questions">Questions {[national && "au Gouvernement", european && "aux institutions européennes"].filter(Boolean).join(" et ")}</h2>
      <p>Les questions écrites et orales que cette personne a posées {[national && "aux ministres", european && "à la Commission européenne, au Conseil et au haut représentant, depuis 2019"].filter(Boolean).join(" ou ")}. Leur texte et la réponse se lisent sur la page officielle.</p>
      <ListFilters action={base} label={national ? "Sujet, thème ou ministre" : "Sujet ou institution"} role={role} {...sought} />
      <Roles roles={[["toutes", "Toutes", questions.total], [WAITING, "Sans réponse", questions.unanswered]]} role={role} href={href} />
      {questions.items.length > 0 ? (
        <ul className="hierarchy">
          {questions.items.map((item) => (
            <li key={item.key}>
              <a className="text-link" href={item.url} rel="noreferrer">{capital(item.title)}<ArrowUpRight size={15} aria-hidden="true" /></a>
              <p className="note">{[item.type && `${capital(item.type)} n° ${item.number}`, item.asked && showDate(item.asked), item.theme && capital(item.theme)].filter(Boolean).join(" · ")}</p>
              {item.minister && <p>À : {item.minister}</p>}
              <p>{outcome(item) && <><strong>{outcome(item)}</strong>{" "}</>}<Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link></p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucune question dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil((role === WAITING ? questions.unanswered : questions.total) / SIZE)} href={href} />
      <FilesRead files={questions.files} />
    </section>
  );
}
