import { capital, showPeriod, type Episode } from "@/lib/core";
import { layOut } from "@/lib/career";

const MOST = 14;

// Une ligne par fonction, une barre par période. Chaque période est aussi écrite : la frise se lit sans la voir.
export function Career({ episodes, today }: { episodes: Episode[]; today: Date }) {
  if (episodes.length < 2) return null;
  const { rows, first, end, ticks, undated } = layOut(episodes, today.getUTCFullYear() + today.getUTCMonth() / 12);
  const place = (year: number) => `${(100 * (year - first)) / (end - first)}%`;
  const line = ({ key, title, organization, bars }: (typeof rows)[number]) => (
    <li key={key}>
      <p><strong>{capital(title)}</strong>{organization && <span>{organization}</span>}</p>
      <div className="track">
        {bars.map(({ id, from, to, openStart, openEnd, current, dated, episode }) => (
          <a href={`#e-${id}`} title={showPeriod(episode)} key={id}
            className={`bar ${dated ? "" : "seen"} ${openStart ? "open-start" : ""} ${openEnd ? "open-end" : ""} ${current ? "current" : ""}`}
            style={{ left: place(from), width: `max(10px, ${(100 * (to - from)) / (end - first)}%)` }}>
            <span className="visually-hidden">{capital(title)} : {showPeriod(episode)}</span>
          </a>
        ))}
      </div>
    </li>
  );
  return (
    <section className="profile-section" aria-labelledby="frise">
      <h2 id="frise">En un coup d’œil</h2>
      <p>De la plus ancienne à la plus récente. Une barre qui s’efface : la date n’est écrite dans aucune pièce.{undated > 0 && ` ${undated} période${undated > 1 ? "s" : ""} sans début ni fin écrits, en clair, aux dates des pièces.`}</p>
      <div className="career">
        <div className="career-years" aria-hidden="true">{ticks.map((year) => <span style={{ left: place(year) }} key={year}>{year}</span>)}</div>
        <ol>{rows.slice(0, MOST).map(line)}</ol>
        {rows.length > MOST && <details className="more"><summary>Voir les {rows.length - MOST} fonctions suivantes</summary><ol>{rows.slice(MOST).map(line)}</ol></details>}
      </div>
    </section>
  );
}
