import { plain, type Episode, type PartialDate } from "@/lib/core";

const YEAR = 365.25 * 24 * 3600 * 1000;
const at = (on: string) => 1970 + new Date(on).getTime() / YEAR;

// Une date sans jour vaut pour tout son mois ou toute son année.
const last = ({ on, precision }: PartialDate) => at(on) + { day: 0, month: 1 / 12, year: 1 }[precision];

// from, to : ce que les pièces attestent. open : une borne que rien n'écrit. dated : une des deux est écrite.
export type Bar = { id: string; from: number; to: number; openStart: boolean; openEnd: boolean; current: boolean; dated: boolean; episode: Episode };
export type Row = { key: string; title: string; organization: string | null; bars: Bar[] };

export function layOut(episodes: Episode[], today: number) {
  const rows = new Map<string, Row>();
  for (const episode of episodes) {
    const { id, title, organization, start, end, firstSeen, seenOn, state } = episode;
    const current = state === "en cours" || state === "à venir";
    const from = start ? at(start.on) : Math.min(at(firstSeen), end ? at(end.on) : Infinity);
    const to = Math.max(from, end ? last(end) : current ? today : at(seenOn));
    // Deux écritures qui ne diffèrent que par la casse, les accents ou l'apostrophe sont sur la même ligne.
    const key = plain(`${title} ${organization?.name ?? ""}`);
    const row = rows.get(key) ?? { key, title, organization: organization?.name ?? null, bars: [] };
    rows.set(key, { ...row, bars: [...row.bars, { id, from, to, openStart: !start, openEnd: !end && !current, current, dated: Boolean(start || end), episode }].sort((a, b) => a.from - b.from) });
  }
  const sorted = [...rows.values()].sort((a, b) => a.bars[0].from - b.bars[0].from);
  const bars = sorted.flatMap((row) => row.bars);
  const first = Math.floor(Math.min(...bars.map((bar) => bar.from)));
  const end = Math.max(first + 1, Math.ceil(Math.max(...bars.map((bar) => bar.to))));
  const step = [1, 2, 5, 10, 20].find((years) => (end - first) / years <= 8) ?? 50;
  const ticks = Array.from({ length: Math.floor(end / step) - Math.ceil(first / step) + 1 }, (_, i) => (Math.ceil(first / step) + i) * step);
  return { rows: sorted, first, end, ticks, undated: bars.filter((bar) => !bar.dated).length };
}
