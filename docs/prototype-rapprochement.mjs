// Prototype du rapprochement de personnes décrit dans AGENTS.md.
//
//   node prototype-rapprochement.mjs [personnes=45000] [graine=7] [--difficile]
//
// La population est FICTIVE : elle sert à comparer des méthodes, pas à prédire la précision réelle.
// Elle contient 2,4 fois plus d'homonymes que la mesure de docs/qualification-personnes.md.
// --difficile : contexte environ deux fois plus rare, erreurs doublées, fréquences de noms fausses d'un facteur 0,3 à 3,3.

const options = process.argv.slice(2);
const difficile = options.includes('--difficile');
const [PERSONNES = 45000, GRAINE = 7] = options.filter(o => !o.startsWith('--')).map(Number);

// Poids et seuils : ceux d'AGENTS.md.
const POIDS = {
  corps: [2.4, -1.6], ministere: [2.4, -0.7], organisme: [3, 0], secondPrenom: [4, -3], fonctionPrecedente: [6, 0],
};
const ECART_MAX = 60; // années entre deux faits
const logit = p => Math.log(p / (1 - p));

// --- 1. Population fictive -------------------------------------------------------------------------------------

let etat = GRAINE >>> 0;
function hasard() {
  etat = (etat | 0) + 0x6D2B79F5 | 0;
  let t = Math.imul(etat ^ etat >>> 15, 1 | etat);
  t = t + Math.imul(t ^ t >>> 7, 61 | t) ^ t;
  return ((t ^ t >>> 14) >>> 0) / 4294967296;
}

// Quelques valeurs très fréquentes, beaucoup de rares, comme les vrais noms.
function distribution(taille, decalage, pente) {
  const poids = Float64Array.from({ length: taille }, (_, i) => 1 / Math.pow(i + decalage, pente));
  const total = poids.reduce((a, b) => a + b, 0);
  let cumul = 0;
  const cumuls = poids.map(p => cumul += p / total);
  return { frequence: i => poids[i] / total, tirer() {
    const x = hasard();
    let bas = 0, haut = taille - 1;
    while (bas < haut) { const milieu = (bas + haut) >> 1; if (cumuls[milieu] < x) bas = milieu + 1; else haut = milieu; }
    return bas;
  } };
}

const prenoms = distribution(1500, 12, 1.25), patronymes = distribution(250000, 60, 0.93), corps = distribution(60, 2, 1);
const presence = difficile
  ? { corps: 0.35, erreurCorps: 0.10, precedente: 0.20, secondPrenom: 0.08 }
  : { corps: 0.60, erreurCorps: 0.05, precedente: 0.45, secondPrenom: 0.20 };

const mentions = [];
for (let personne = 0; personne < PERSONNES; personne++) {
  const prenom = prenoms.tirer(), patronyme = patronymes.tirer(), sonCorps = corps.tirer(), second = prenoms.tirer();
  const attache = sonCorps % 15;
  let annee = 1985 + Math.floor(hasard() * 36), derniere = null, actes = 1;
  while (actes < 25 && hasard() < 0.74) actes++;
  for (let k = 0; k < actes && annee < 2027; k++) {
    const ministere = hasard() < 0.85 ? attache : Math.floor(hasard() * 15);
    const organisme = ministere * 200 + Math.floor(hasard() ** 2 * 200);
    const fonction = organisme * 50 + Math.floor(hasard() * 50);
    const corpsCite = hasard() < presence.corps ? (hasard() < presence.erreurCorps ? Math.floor(hasard() * 60) : sonCorps) : null;
    mentions.push({
      personne, prenom, patronyme, ministere, organisme, fonction, annee, corps: corpsCite,
      precedente: derniere !== null && hasard() < presence.precedente ? derniere : null,
      second: hasard() < presence.secondPrenom ? second : null,
    });
    derniere = fonction;
    annee += Math.floor(hasard() * 6);
  }
}

// --- 2. Rapprochement : fonction pure, mentions -> numéro de fiche --------------------------------------------

const groupesDeNoms = new Map();
mentions.forEach((m, i) => {
  const nom = m.prenom * 250000 + m.patronyme;
  groupesDeNoms.has(nom) ? groupesDeNoms.get(nom).push(i) : groupesDeNoms.set(nom, [i]);
});
const personnesEstimees = groupesDeNoms.size * 1.03;

function erreurDeFrequence(nom) {
  if (!difficile) return 1;
  let h = (nom * 2654435761) >>> 0;
  h ^= h >>> 15;
  h = Math.imul(h, 2246822519) >>> 0;
  return Math.exp((h / 4294967296 - 0.5) * 2.4);
}

// -ln(N x f) : positif pour un nom rare, négatif pour un nom courant.
function scoreDuNom(m) {
  const f = prenoms.frequence(m.prenom) * patronymes.frequence(m.patronyme) * erreurDeFrequence(m.prenom * 250000 + m.patronyme);
  return -Math.log(Math.max(1e-6, personnesEstimees * f));
}

function scoreDePaire(a, b, base) {
  const [avant, apres] = a.annee <= b.annee ? [a, b] : [b, a];
  if (apres.annee - avant.annee > ECART_MAX) return -50;
  const indice = ([accord, desaccord], x, y) => x === null || y === null ? 0 : x === y ? accord : desaccord;
  return base + indice(POIDS.corps, a.corps, b.corps) + indice(POIDS.ministere, a.ministere, b.ministere)
    + indice(POIDS.organisme, a.organisme, b.organisme) + indice(POIDS.secondPrenom, a.second, b.second)
    + (apres.precedente !== null && apres.precedente === avant.fonction ? POIDS.fonctionPrecedente[0] : 0);
}

function rapprocher(methode, seuil) {
  const fiche = new Int32Array(mentions.length);
  let suivante = 0;
  const publier = indices => { for (const i of indices) fiche[i] = suivante; suivante++; };
  for (const indices of groupesDeNoms.values()) {
    if (methode === 'actuelle') { indices.forEach(i => publier([i])); continue; }
    if (methode === 'nom' || indices.length === 1) { publier(indices); continue; }
    const base = scoreDuNom(mentions[indices[0]]);
    if (methode === 'rarete') { base >= logit(seuil) ? publier(indices) : indices.forEach(i => publier([i])); continue; }

    // Lien moyen : réunir les deux groupes les plus proches tant que leur score moyen dépasse le seuil.
    const n = indices.length, groupes = indices.map(i => [i]);
    const score = Array.from({ length: n }, () => new Float64Array(n));
    for (let i = 0; i < n; i++) for (let j = i + 1; j < n; j++)
      score[i][j] = score[j][i] = scoreDePaire(mentions[indices[i]], mentions[indices[j]], base);
    let actifs = groupes.map((_, i) => i);
    while (actifs.length > 1) {
      let meilleur = -Infinity, a = 0, b = 0;
      for (let x = 0; x < actifs.length; x++) for (let y = x + 1; y < actifs.length; y++)
        if (score[actifs[x]][actifs[y]] > meilleur) { meilleur = score[actifs[x]][actifs[y]]; a = actifs[x]; b = actifs[y]; }
      if (meilleur < logit(seuil)) break;
      const ta = groupes[a].length, tb = groupes[b].length;
      for (const k of actifs) if (k !== a && k !== b)
        score[a][k] = score[k][a] = (score[a][k] * ta + score[b][k] * tb) / (ta + tb);
      groupes[a].push(...groupes[b]);
      actifs = actifs.filter(k => k !== b);
    }
    actifs.forEach(k => publier(groupes[k]));
  }
  return { fiche, total: suivante };
}

// --- 3. Mesure --------------------------------------------------------------------------------------------------

const paires = effectifs => { let s = 0; for (const n of effectifs.values()) s += n * (n - 1) / 2; return s; };
const compter = cle => { const c = new Map(); mentions.forEach((m, i) => c.set(cle(m, i), (c.get(cle(m, i)) ?? 0) + 1)); return c; };

function afficher(libelle, { fiche, total }) {
  const justes = paires(compter((m, i) => `${fiche[i]}/${m.personne}`));
  const reunies = paires(compter((_, i) => fiche[i])), aReunir = paires(compter(m => m.personne));
  const membres = new Map();
  mentions.forEach((m, i) => { if (!membres.has(fiche[i])) membres.set(fiche[i], new Set()); membres.get(fiche[i]).add(m.personne); });
  const melees = [...membres.values()].filter(s => s.size > 1).length;
  const pc = x => `${(100 * x).toFixed(1).replace('.', ',')} %`.padStart(8);
  console.log(libelle.padEnd(38), `fiches ${String(total).padStart(7)}`, ` précision ${reunies ? pc(justes / reunies) : '     n/a'}`,
    ` rappel ${pc(justes / aReunir)}`, ` fiches mêlant deux personnes ${String(melees).padStart(6)} (${pc(melees / total).trim()})`);
}

console.log(`${PERSONNES} personnes, ${mentions.length} mentions, ${groupesDeNoms.size} noms distincts${difficile ? ', conditions difficiles' : ''}`);
afficher('Règle actuelle, sans naissance', rapprocher('actuelle'));
afficher('Nom identique', rapprocher('nom'));
afficher('Nom et rareté, seuil 0,90', rapprocher('rarete', 0.90));
afficher('Nom, rareté et contexte, seuil 0,99', rapprocher('contexte', 0.99));
const debut = performance.now();
const final = rapprocher('contexte', 0.90);
const duree = performance.now() - debut;
afficher('Nom, rareté et contexte, seuil 0,90', final);
console.log(`Rapprochement complet : ${(duree / 1000).toFixed(1)} s sur un cœur, hors lecture et écriture en base.`);
