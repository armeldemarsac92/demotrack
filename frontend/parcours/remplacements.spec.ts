import { expect, test } from "@playwright/test";
import type { Doubt, Organization } from "../lib/core";
import { currentOf } from "../lib/successors";

const doubt = (id: string): Doubt => ({ id, name: `Service ${id}`, reasons: ["même libellé"] });
const service = (id: string, next: string | null, doubts: Doubt[], certain = false) => ({
  id,
  replacedBy: next && certain ? [{ id: next, name: `Service ${next}`, on: "2020-01-01", proofs: [] }] : [],
  moves: next ? [{ kind: "remplacement", newer: false, other: { id: next, name: `Service ${next}` }, on: "2020-01-01", effective: true, phrase: null, act: "", proofs: [], doubts }] : [],
}) satisfies Pick<Organization, "id" | "replacedBy" | "moves">;

const today = (...services: ReturnType<typeof service>[]) => currentOf(services[0], async (id) => services.find((one) => one.id === id) ?? null);

test("l'organisme actuel garde le doute de chaque remplacement", async () => {
  expect(await today(service("A", "B", [doubt("A"), doubt("B")]), service("B", "C", [doubt("B"), doubt("C")]), service("C", null, [])))
    .toEqual([{ id: "C", name: "Service C", doubts: [doubt("A"), doubt("B"), doubt("C")] }]);
});

test("un remplacement établi n'ajoute aucun doute", async () => {
  expect(await today(service("A", "B", []), service("B", null, []))).toEqual([{ id: "B", name: "Service B", doubts: [] }]);
  expect(await today(service("A", "B", [doubt("B")], true), service("B", null, []))).toEqual([{ id: "B", name: "Service B", doubts: [] }]);
});
