import Link from "next/link";
import { Doubts } from "@/components/doubts";
import { showDate, type Meetings } from "@/lib/core";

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

export function MeetingRows({ items, about }: { items: Meetings["items"]; about: string }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => {
        const probable = (id: string) => item.doubts.some((doubt) => doubt.id === id) && " (probable)";
        const hosts = item.hosts.filter((host) => host.id !== about);
        const guests = item.guests.filter((guest) => guest.id !== about);
        const self = item.hosts.find((host) => host.id === about);
        return (
          <li key={item.id}>
            <h3>{item.subject}</h3>
            <p className="note">{item.date && `${showDate(item.date)}, `}{item.service}{item.place && ` · ${item.place}`}</p>
            {self?.office && <p>Pour la Commission, au titre de : {offices[self.office] ?? self.office}</p>}
            {hosts.length > 0 && (
              <p>{self ? "Avec" : "Pour la Commission"} : {hosts.map((host, i) => (
                <span key={host.id}>{i > 0 && ", "}<Link className="text-link" href={`/personnes/${host.id}`} prefetch={false}>{host.name}</Link>{host.office && ` (${offices[host.office] ?? host.office})`}{probable(host.id)}</span>
              ))}</p>
            )}
            {guests.length + item.others.length > 0 && (
              <p>{self ? "Reçus" : "Autres organismes reçus"} : {guests.map((guest, i) => (
                <span key={guest.id}>{i > 0 && ", "}<Link className="text-link" href={`/organisations/${guest.id}`} prefetch={false}>{guest.name}</Link>{probable(guest.id)}</span>
              ))}{guests.length > 0 && item.others.length > 0 && ", "}{item.others.join(", ")}</p>
            )}
            <Doubts doubts={item.doubts} />
            <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.subject}</span></Link></p>
          </li>
        );
      })}
    </ul>
  );
}

// id : la fiche ouverte. kind : personnes ou organismes, comme dans l'adresse de l'API.
export function MeetingsSection({ meetings, kind, id }: { meetings: Meetings; kind: "personnes" | "organismes"; id: string }) {
  if (meetings.total === 0) return null;
  return (
    <section className="profile-section" aria-labelledby="rencontres">
      <h2 id="rencontres">Rencontres à la Commission européenne</h2>
      <p>{meetings.total.toLocaleString("fr-FR")} rencontre{meetings.total > 1 && "s"} publiée{meetings.total > 1 && "s"} par la Commission, avec un organisme français inscrit au registre de transparence.</p>
      <MeetingRows items={meetings.items} about={id} />
      {meetings.total > meetings.items.length && <p><Link className="text-link" href={`/rencontres/${kind}/${id}`} prefetch={false}>Voir toutes les rencontres</Link></p>}
    </section>
  );
}
