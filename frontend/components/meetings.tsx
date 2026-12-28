import Link from "next/link";
import { Doubts } from "@/components/doubts";
import { showDate, showDay, type Meetings } from "@/lib/core";

// Les fonctions les plus fréquentes, en français. Les autres restent telles que la Commission les écrit.
const offices: Record<string, string> = {
  President: "présidence de la Commission",
  "Executive Vice-President": "vice-présidence exécutive",
  "Vice-President": "vice-présidence",
  "High Representative": "haute représentation",
  Commissioner: "membre de la Commission",
  "Cabinet member": "membre de cabinet",
  "Director-General": "direction générale",
  "Deputy Director-General": "direction générale adjointe",
  Director: "direction",
};

// nature : la fin de l’adresse, dans l’API comme sur le site.
export type Nature = "rencontres" | "auditions" | "agendas" | "contacts";
export const natures = {
  rencontres: {
    title: "Rencontres à la Commission européenne", one: "rencontre", every: "toutes les rencontres", self: "Pour la Commission, au titre de", people: "Pour la Commission", received: "Reçus", others: "Autres organismes reçus",
    source: "par la Commission, avec un organisme français inscrit au registre de transparence",
  },
  auditions: {
    title: "Auditions à l’Assemblée nationale", one: "audition", every: "toutes les auditions", self: "Au titre de", people: "Personnes entendues", received: "Organismes représentés", others: "Autres organismes représentés",
    source: "dans l’ordre du jour des commissions depuis juin 2017",
  },
  // Tout sur une même page. Les mots de chaque ligne viennent alors de sa nature.
  contacts: {
    title: "Rencontres, auditions et lobbying", one: "fait", every: "tous les faits", self: "Au titre de", people: "Personnes nommées", received: "Déclaré par ou pour", others: "Déclaré par ou pour", source: "",
  },
  agendas: {
    title: "Agendas publics", one: "rendez-vous", every: "tous les rendez-vous", self: "Au titre de", people: "Personnes nommées", received: "Organismes cités", others: "Organismes cités",
    source: "dans l’agenda de l’Élysée depuis mai 2017, ou dans celui des ministères de l’Éducation nationale et de la Recherche",
  },
};

const natureOf: Record<string, Nature> = { "rencontre à la Commission européenne": "rencontres", audition: "auditions", "rendez-vous": "agendas", "action de lobbying": "contacts" };
const labels: Record<Nature, string> = { rencontres: "Rencontre à la Commission européenne", auditions: "Audition à l’Assemblée nationale", agendas: "Agenda public", contacts: "Action de lobbying déclarée" };

export function MeetingRows({ items, about, nature }: { items: Meetings["items"]; about: string; nature: Nature }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => {
        const own = natureOf[item.kind] ?? nature;
        const words = natures[own];
        const probable = (id: string) => item.doubts.some((doubt) => doubt.id === id) && " (probable)";
        const hosts = item.hosts.filter((host) => host.id !== about);
        const guests = item.guests.filter((guest) => guest.id !== about);
        const self = item.hosts.find((host) => host.id === about);
        return (
          <li key={item.id}>
            <h3>{item.subject}</h3>
            <p className="note">{[nature === "contacts" && labels[own], item.date && (item.until ? `exercice du ${showDate(item.date)} au ${showDate(item.until)}` : showDate(item.date)), item.hour, item.service].filter(Boolean).join(", ")}{item.place && ` · ${item.place}`}</p>
            {self?.office && <p>{words.self} : {offices[self.office] ?? self.office}</p>}
            {hosts.length > 0 && (
              <p>{self ? "Avec" : words.people} : {hosts.map((host, i) => (
                <span key={host.id}>{i > 0 && ", "}<Link className="text-link" href={`/personnes/${host.id}`} prefetch={false}>{host.name}</Link>{host.office && ` (${offices[host.office] ?? host.office})`}{probable(host.id)}</span>
              ))}</p>
            )}
            {guests.length + item.others.length > 0 && (
              <p>{self ? words.received : words.others} : {guests.map((guest, i) => (
                <span key={guest.id}>{i > 0 && ", "}<Link className="text-link" href={`/organisations/${guest.id}`} prefetch={false}>{guest.name}</Link>{probable(guest.id)}</span>
              ))}{guests.length > 0 && item.others.length > 0 && ", "}{item.others.join(", ")}</p>
            )}
            {item.before.map((old) => (
              <p className="note" key={old.id}>Écrit autrement jusqu’au {showDay(old.seen)} : « {old.subject} » <Link className="text-link" href={`/preuves/${old.id}`} prefetch={false}>Pièce<span className="visually-hidden"> de l’ancienne écriture : {old.subject}</span></Link></p>
            ))}
            {item.left && <p className="note">Absent de l’édition du {showDay(item.left)}. La source ne dit pas pourquoi.</p>}
            <Doubts doubts={item.doubts} />
            <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.subject}</span></Link></p>
          </li>
        );
      })}
    </ul>
  );
}

// Ouvre la page commune, si la fiche a au moins un de ces faits.
export const ContactsLink = ({ kind, id, shown }: { kind: "personnes" | "organismes"; id: string; shown: boolean }) => shown && (
  <p><Link className="text-link" href={`/contacts/${kind}/${id}`} prefetch={false}>Voir rencontres, auditions{kind === "organismes" && " et lobbying"} dans l’ordre des dates</Link></p>
);

// id : la fiche ouverte. kind : personnes ou organismes, comme dans l'adresse de l'API.
export function MeetingsSection({ meetings, kind, id, nature }: { meetings: Meetings; kind: "personnes" | "organismes"; id: string; nature: Nature }) {
  if (meetings.total === 0) return null;
  const words = natures[nature];
  return (
    <section className="profile-section" aria-labelledby={nature}>
      <h2 id={nature}>{words.title}</h2>
      <p>{meetings.total.toLocaleString("fr-FR")} {words.one}{meetings.total > 1 && !words.one.endsWith("s") && "s"} publiée{meetings.total > 1 && "s"} {words.source}.</p>
      <MeetingRows items={meetings.items} about={id} nature={nature} />
      {meetings.total > meetings.items.length && <p><Link className="text-link" href={`/${nature}/${kind}/${id}`} prefetch={false}>Voir {words.every}</Link></p>}
    </section>
  );
}
