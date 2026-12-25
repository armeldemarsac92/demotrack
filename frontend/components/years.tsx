import type { Year } from "@/lib/core";

// Les totaux d'une liste, année par année. Sans montant, la colonne n'est pas montrée.
export function Years({ years, caption, unit }: { years: Year[]; caption: string; unit: string }) {
  const priced = years.some((line) => line.median !== null);
  return (
    <table className="years">
      <caption>{caption}</caption>
      <thead><tr><th scope="col">Année</th><th scope="col">{unit}</th>{priced && <th scope="col">Montant médian</th>}</tr></thead>
      <tbody>
        {years.map((line) => (
          <tr key={line.year}>
            <th scope="row">{line.year ?? "Date impossible"}</th>
            <td>{line.count.toLocaleString("fr-FR")}</td>
            {priced && <td>{line.median === null ? "Non publié" : line.median.toLocaleString("fr-FR", { style: "currency", currency: "EUR", maximumFractionDigits: 0 })}</td>}
          </tr>
        ))}
      </tbody>
    </table>
  );
}
