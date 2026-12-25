import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { FileText } from "lucide-react";
import { FilesRead } from "@/components/files";
import { Pager, Roles } from "@/components/lists";
import { ContractRows, ContractYears } from "@/components/contracts";
import { isId, readCore, type Contracts } from "@/lib/core";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<{ page?: string | string[]; role?: string | string[] }> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,3}$/.test(String(query.page)) ? Number(query.page) : 1;
  const role = query.role === "titulaire" ? "titulaire" : "acheteur";
  const contracts = isId(id) ? await readCore<Contracts>(`organismes/${id}/marches?role=${encodeURIComponent(role)}&page=${page}&limite=${SIZE}`) : null;
  if (!contracts) notFound();
  // Une ancienne adresse, ou un organisme sans marché connu.
  if (contracts.awarded + contracts.won === 0) redirect(`/organisations/${id}`);
  return { id, page, role, contracts };
}

export async function generateMetadata(props: Props) {
  return { title: `Marchés publics : ${(await read(props)).contracts.name}`, robots: { index: false } };
}

export default async function ContractsPage(props: Props) {
  const { id, page, role, contracts } = await read(props);
  const href = (to: number, as: string = role) => `/organisations/${id}/marches?role=${encodeURIComponent(as)}&page=${to}`;

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Marchés publics</div>
        <h1>{contracts.name}</h1>
        <p>D’après les données essentielles de la commande publique, publiées depuis 2019. <Link className="text-link" href={`/organisations/${id}`} prefetch={false}>Voir la fiche</Link></p>
      </header>
      <Roles roles={[["acheteur", "Passés", contracts.awarded], ["titulaire", "Obtenus", contracts.won]]} role={role} href={href} />
      {contracts.years.length > 0 && <ContractYears years={contracts.years} />}
      {contracts.items.length > 0 ? <ContractRows items={contracts.items} /> : <p className="empty">Aucun marché dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil((role === "titulaire" ? contracts.won : contracts.awarded) / SIZE)} href={href} />
      <FilesRead files={contracts.files} />
    </div>
  );
}
