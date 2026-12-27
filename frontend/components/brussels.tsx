import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { showDate, showDay, type Brussels, type Doubt, type Reference } from "@/lib/core";

// Le registre est rédigé en anglais. Une valeur inconnue d'ici est montrée telle quelle.
const french: Record<string, string> = {
  "Academic institutions": "Établissement universitaire",
  "Associations and networks of public authorities": "Association ou réseau d’autorités publiques",
  "Companies & groups": "Entreprise ou groupe",
  "Law firms": "Cabinet d’avocats",
  "Non-governmental organisations, platforms and networks and similar": "Organisation non gouvernementale, plateforme ou réseau",
  "Other organisations, public or mixed entities": "Autre organisme, public ou mixte",
  "Professional consultancies": "Cabinet de conseil",
  "Self-employed individuals": "Indépendant",
  "Think tanks and research institutions": "Groupe de réflexion ou institut de recherche",
  "Trade and business associations": "Association professionnelle ou commerciale",
  "Trade unions and professional associations": "Syndicat ou association professionnelle",
  "Advances interests of their clients": "Défend les intérêts de ses clients",
  "Promotes their own interests or the collective interests of their members": "Défend ses intérêts ou ceux de ses membres",
  "Does not represent commercial interests": "Ne représente pas d’intérêts commerciaux",
  "Agriculture and rural development": "Agriculture et développement rural",
  "Banking and financial services": "Banque et services financiers",
  "Borders and security": "Frontières et sécurité",
  "Business and industry": "Entreprises et industrie",
  "Climate action": "Climat",
  Competition: "Concurrence",
  Consumers: "Consommateurs",
  "Culture and media": "Culture et médias",
  Customs: "Douanes",
  "Digital economy and society": "Économie et société numériques",
  "Economy, finance and the euro": "Économie, finances et euro",
  "Education and training": "Éducation et formation",
  "Employment and social affairs": "Emploi et affaires sociales",
  Energy: "Énergie",
  Enlargement: "Élargissement",
  Environment: "Environnement",
  "European neighbourhood policy": "Politique européenne de voisinage",
  "External relations": "Relations extérieures",
  "Food safety": "Sécurité des aliments",
  "Foreign affairs and security policy": "Affaires étrangères et sécurité",
  "Fraud prevention": "Lutte contre la fraude",
  "Humanitarian aid and civil protection": "Aide humanitaire et protection civile",
  "Institutional affairs": "Affaires institutionnelles",
  "International co-operation and development": "Coopération internationale et développement",
  "Justice and fundamental rights": "Justice et droits fondamentaux",
  "Maritime affairs and fisheries": "Affaires maritimes et pêche",
  "Migration and asylum": "Migrations et asile",
  "Public health": "Santé publique",
  "Regional policy": "Politique régionale",
  "Research and innovation": "Recherche et innovation",
  "Single market": "Marché unique",
  Taxation: "Fiscalité",
  Trade: "Commerce",
  "Trans-European Networks": "Réseaux transeuropéens",
  Transport: "Transports",
  Youth: "Jeunesse",
};
const say = (value: string) => french[value] ?? value;
const euros = (value: string) => Number(value).toLocaleString("fr-FR");
const count = (value: string) => Number(value).toLocaleString("fr-FR");

// « 25000-49999 », « -10000 », « 10000000- » ou « 1647798 ».
function amount(value: string) {
  if (!value.includes("-")) return `${euros(value)} €`;
  const [low, high] = value.split("-");
  if (low && high) return `de ${euros(low)} à ${euros(high)} €`;
  return low ? `${euros(low)} € ou plus` : `moins de ${euros(high)} €`;
}

const names = (list: Reference[], doubts: Doubt[]) => list.map((org, i) => (
  <span key={org.id}>{i > 0 && ", "}<Link className="text-link" href={`/organisations/${org.id}`} prefetch={false}>{org.name}</Link>{doubts.some((doubt) => doubt.id === org.id) && " (probable)"}</span>
));

function Registrations({ items, served }: { items: Brussels["registered"]; served: boolean }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.id}>
          {served && <h4>{names(item.registrants, item.doubts)}</h4>}
          {item.left && <p><span className="tag">Absent de la dernière édition</span> Vu pour la dernière fois au registre le {showDay(item.left)}. Aucune pièce ne dit quand l’inscription a pris fin.</p>}
          {item.category && <p>{say(item.category)}. {item.represents && `${say(item.represents)}.`}</p>}
          {item.measure && item.amount && <p>{item.measure[0].toUpperCase() + item.measure.slice(1)}{item.measure === "budget" ? " total" : " de lobbying"}{item.year && ` en ${item.year}`} : <strong>{amount(item.amount)}</strong></p>}
          {item.staff && <p>{count(item.staff)} personne{Number(item.staff) >= 2 && "s"} chargée{Number(item.staff) >= 2 && "s"} de ces activités{item.fullTime && `, soit ${count(item.fullTime)} en équivalent temps plein`}.</p>}
          {!served && item.clients.length > 0 && <p>Clients déclarés : {names(item.clients, item.doubts)}</p>}
          <Doubts doubts={item.doubts} />
          {item.subjects.length > 0 && (
            <details className="more">
              <summary>Domaines d’intérêt ({item.subjects.length})</summary>
              <ul>{item.subjects.map((subject) => <li key={subject}>{say(subject)}</li>)}</ul>
            </details>
          )}
          <p className="note">{item.since && `Inscription le ${showDate(item.since)}, `}numéro {item.number}</p>
          <p><a className="text-link" href={item.url} rel="noreferrer">Page officielle de l’inscrit<span className="visually-hidden"> {item.number}</span><ArrowUpRight size={15} aria-hidden="true" /></a> <Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : inscription {item.number}</span></Link></p>
        </li>
      ))}
    </ul>
  );
}

export function BrusselsSection({ brussels }: { brussels: Brussels }) {
  if (brussels.registered.length + brussels.served.length === 0) return null;
  return (
    <section className="profile-section" aria-labelledby="bruxelles">
      <h2 id="bruxelles">Lobbying à Bruxelles</h2>
      <p>Déclaré au registre de transparence de l’Union européenne. Seuls les organismes dont le siège est en France sont repris.</p>
      {brussels.registered.length > 0 && <Registrations items={brussels.registered} served={false} />}
      {brussels.served.length > 0 && <><h3>Cité comme client par</h3><Registrations items={brussels.served} served /></>}
    </section>
  );
}
