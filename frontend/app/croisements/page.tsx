import { notFound } from "next/navigation";
import { Combine } from "lucide-react";
import { LinkLine, Name, PeriodNote } from "@/components/links";
import { Pager } from "@/components/lists";
import { capital, readCore, type Crossings, type Role } from "@/lib/core";
import { readLimits, textOf } from "@/lib/links";

export const metadata = { title: "Croisements" };

const SIZE = 50;
const nameOf = (role: Role) => (role.role ? `${capital(role.role)} (${role.kind})` : capital(role.kind));

function RoleChoice({ label, name, value, roles }: { label: string; name: string; value: string; roles: Role[] }) {
  return (
    <label className="role-choice">{label}
      <select name={name} defaultValue={value} required>
        <option value="">Choisir</option>
        <optgroup label="Activités">{roles.filter((role) => role.role).map((role) => <option value={role.key} key={role.key}>{nameOf(role)}</option>)}</optgroup>
        <optgroup label="Fonctions">{roles.filter((role) => !role.role).map((role) => <option value={role.key} key={role.key}>{nameOf(role)}</option>)}</optgroup>
      </select>
    </label>
  );
}

export default async function CrossingsPage({ searchParams }: { searchParams: Promise<Record<string, string | string[] | undefined>> }) {
  const query = await searchParams;
  const { since, until, page } = readLimits(query);
  const [first, second] = [textOf(query.premier), textOf(query.second)];
  const asked = Object.entries({ premier: first, second, depuis: since, jusqua: until }).filter(([, value]) => value);
  const crossings = await readCore<Crossings>(`croisements?${new URLSearchParams([...asked, ["page", String(page)]])}`);
  if (!crossings) notFound();
  const { roles, total, items } = crossings;
  const [one, two] = [first, second].map((key) => roles.find((role) => role.key === key));

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Combine size={18} aria-hidden="true" /> Croisements</div>
        <h1>Qui cumule deux rôles ?</h1>
        <p>Choisissez deux rôles : par exemple, les titulaires de marchés qui sont aussi clients d’un représentant d’intérêts. Cumuler deux rôles n’a rien d’irrégulier en soi, et ne prouve aucun lien entre les deux.</p>
      </header>
      <form className="graph-filters list-filters" action="/croisements" method="get" aria-label="Choisir deux rôles">
        <RoleChoice label="Premier rôle" name="premier" value={first} roles={roles} />
        <RoleChoice label="Second rôle" name="second" value={second} roles={roles} />
        <label>De<input name="depuis" type="number" min={1950} max={2100} placeholder="2019" defaultValue={since} /></label>
        <label>À<input name="jusqua" type="number" min={1950} max={2100} placeholder="2026" defaultValue={until} /></label>
        <button className="button button-primary" type="submit">Croiser</button>
      </form>
      {one && two && (
        <section className="linked" aria-label="Résultats">
          <PeriodNote since={since} until={until} />
          <p className="note" role="status">{total.toLocaleString("fr-FR")} fiche{total > 1 && "s"}</p>
          {items.length === 0 && <p className="empty">Aucune fiche n’a ces deux rôles{(since || until) && " pendant ces années"}.</p>}
          <ul className="hierarchy">
            {items.map(({ card, first: held, second: other }) => (
              <li key={card.id}>
                <Name node={card} />
                <LinkLine link={{ kind: nameOf(one), ...held }} names={card.name} unit={one.role ? "activité" : "fonction"} kind />
                <LinkLine link={{ kind: nameOf(two), ...other }} names={card.name} unit={two.role ? "activité" : "fonction"} kind />
              </li>
            ))}
          </ul>
          <Pager page={page} pages={Math.ceil(total / SIZE)} href={(to) => `/croisements?${new URLSearchParams([...asked, ["page", String(to)]])}`} />
        </section>
      )}
    </div>
  );
}
