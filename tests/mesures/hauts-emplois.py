#!/usr/bin/env python3
"""Pour chaque haut emploi, la part des jours depuis 2017 où la base connaît un titulaire (#445).

Usage : hauts-emplois.py <commande qui lit une requête SQL sur l'entrée et rend du CSV>
Exemple : hauts-emplois.py psql --csv -q -d demotrack

Un titulaire couvre son poste depuis sa nomination jusqu'à sa fin attestée, sinon jusqu'au titulaire suivant.
Sans fin ni successeur, il le couvre encore : la dernière colonne dit combien de jours reposent sur une nomination de plus de cinq ans.
"""
import csv, io, re, subprocess, sys, unicodedata
from collections import defaultdict
from datetime import date, timedelta

FROM, TODAY, OLD, TOP = date(2017, 1, 1), date.today(), timedelta(days=5 * 365), 25

DEPARTMENTS = """Ain;Aisne;Allier;Alpes-de-Haute-Provence;Hautes-Alpes;Alpes-Maritimes;Ardèche;Ardennes;Ariège;Aube;Aude;Aveyron;Bouches-du-Rhône;Calvados;Cantal;Charente;Charente-Maritime;Cher;Corrèze
Corse-du-Sud;Haute-Corse;Côte-d'Or;Côtes-d'Armor;Creuse;Dordogne;Doubs;Drôme;Eure;Eure-et-Loir;Finistère;Gard;Haute-Garonne;Gers;Gironde;Hérault;Ille-et-Vilaine;Indre;Indre-et-Loire;Isère;Jura;Landes
Loir-et-Cher;Loire;Haute-Loire;Loire-Atlantique;Loiret;Lot;Lot-et-Garonne;Lozère;Maine-et-Loire;Manche;Marne;Haute-Marne;Mayenne;Meurthe-et-Moselle;Meuse;Morbihan;Moselle;Nièvre;Nord;Oise;Orne
Pas-de-Calais;Puy-de-Dôme;Pyrénées-Atlantiques;Hautes-Pyrénées;Pyrénées-Orientales;Bas-Rhin;Haut-Rhin;Rhône;Haute-Saône;Saône-et-Loire;Sarthe;Savoie;Haute-Savoie;Paris;Seine-Maritime;Seine-et-Marne
Yvelines;Deux-Sèvres;Somme;Tarn;Tarn-et-Garonne;Var;Vaucluse;Vendée;Vienne;Haute-Vienne;Vosges;Yonne;Territoire de Belfort;Essonne;Hauts-de-Seine;Seine-Saint-Denis;Val-de-Marne;Val-d'Oise
Guadeloupe;Martinique;Guyane;La Réunion;Mayotte""".replace("\n", ";").split(";")
ACADEMIES = """Aix-Marseille;Amiens;Besançon;Bordeaux;Clermont-Ferrand;Corse;Créteil;Dijon;Grenoble;Guadeloupe;Guyane;Lille;Limoges;Lyon;Martinique;Mayotte;Montpellier;Nancy-Metz;Nantes;Nice;Normandie;Orléans-Tours;Paris;Poitiers;Reims;Rennes;La Réunion;Strasbourg;Toulouse;Versailles""".split(";")
# Le pays de l'annuaire, quand le décret l'écrit autrement.
COUNTRIES = {"COREE DU SUD": ["COREE"], "BIRMANIE": ["BIRMANIE", "MYANMAR"], "REPUBLIQUE TCHEQUE": ["TCHEQUE", "TCHEQUIE"], "MACEDOINE DU NORD": ["MACEDOINE"], "ESWATINI": ["ESWATINI", "SWAZILAND"],
             "ALGERIE": ["ALGERIE", "ALGERIENNE"], "GABON": ["GABON", "GABONAISE"], "ITALIE": ["ITALIE", "ITALIENNE"], "PORTUGAL": ["PORTUGAL", "PORTUGAISE"], "GRECE": ["GRECE", "HELLENIQUE"],
             "LIBAN": ["LIBAN", "LIBANAISE"], "TUNISIE": ["TUNISIE", "TUNISIENNE"], "TOGO": ["TOGO", "TOGOLAISE"], "RWANDA": ["RWANDA", "RWANDAISE"], "SYRIE": ["SYRIE", "SYRIENNE"],
             "LIBYE": ["LIBYE", "LIBYENNE"], "SLOVAQUIE": ["SLOVAQUIE", "SLOVAQUE"], "BIELORUSSIE": ["BIELORUSSIE", "BELARUS"]}

run = lambda sql: list(csv.DictReader(io.StringIO(subprocess.run(sys.argv[1:], input=sql, capture_output=True, text=True, check=True).stdout)))
plain = lambda text: re.sub(r"[^A-Z0-9]+", " ", unicodedata.normalize("NFKD", text or "").encode("ascii", "ignore").decode().upper()).strip()
day = lambda text: date.fromisoformat(text) if text else None


def longest(text, names):
    """Le plus long nom écrit en entier dans le texte : « Haute-Loire » plutôt que « Loire »."""
    found = [(len(word), post) for post, words in names.items() for word in words if f" {word} " in f" {text} "]
    return max(found)[1] if found else None


embassies = {}
for row in run("SELECT DISTINCT label FROM core.org_mention WHERE source = 'dila' AND label ~* '^ambassade de France ' AND last_seen > (SELECT max(last_seen) - 60 FROM core.org_mention WHERE source = 'dila')"):
    country = plain(re.split(r"\s*[-–—]\s+|\s[-–—]\s*|,| et | \(", re.sub(r"(?i)^ambassade de France ", "", row["label"]))[0])
    embassies[country] = COUNTRIES.get(country, [country])
central = {r["id"]: r["name"] for r in run("""SELECT DISTINCT o.id, o.name FROM live.org o JOIN live.org_member k ON k.org_id = o.id JOIN core.org_mention m ON m.id = k.mention_id
    JOIN live.edge e ON e.from_id = o.id AND e.kind = 'rattachement' JOIN live.org p ON p.id = e.to_id
    WHERE m.source = 'dila' AND m.attributes->>'type' LIKE 'Administration centrale%' AND m.label ~* '^(direction|délégation) ' AND p.name ~* '^minist'
      AND m.last_seen > (SELECT max(last_seen) - 60 FROM core.org_mention WHERE source = 'dila')""")}
agencies = {r["id"]: r["name"] for r in run("SELECT DISTINCT o.id, o.name FROM live.org o JOIN live.org_member k ON k.org_id = o.id WHERE k.source = 'operateurs' AND o.identified AND o.name ~* '^agence '")}
departments = {d: [plain(d)] for d in DEPARTMENTS}
academies = {a: [plain(a)] + (["CAEN", "ROUEN"] if a == "Normandie" else []) for a in ACADEMIES}


# « Directeur des services judiciaires » dit sa direction sans la nommer.
heads = lambda text: re.sub(r"^((CHEFFE|CHEF) DE SERVICE )?(DIRECTION|DIRECTEUR|DIRECTRICE|DELEGATION|DELEGUEE?)( GENERALE?| MINISTERIEL(LE)?)*( INTERMINISTERIEL)?(?:LE)?( DE LA DIRECTION)?( (DE|DU|DES|A|AU|AUX))?( (LA|L|LES))?\b",
                              lambda m: "INTERMINISTERIEL" if m[5] else "", plain(text)).strip()
# « Direction des affaires juridiques - ministère… » : plusieurs ministères en ont une, seul le rattachement tranche.
by_name = {heads(re.sub(r"\(.*?\)|, porte-parole.*", "", name)): org for org, name in central.items() if " - " not in name}


def post(row):
    """Le type et le poste d'une fonction, ou rien."""
    title, org = plain(row["title"]), plain(row["org"])
    if re.match(r"PREF(ET|ETE)( DE POLICE)?\b", title) and not re.search(r"PREF(ET|ETE) (DELEGUEE?|MARITIME|HORS CADRE|CHARGEE?|ADJOINTE?)|SOUS PREFET", title.split(" PREFET", 1)[0]):
        # « Préfet de la région Bretagne, préfet d'Ille-et-Vilaine » : le département est après la région.
        where = re.split(r"PREF(?:ET|ETE) ", title)[-1] if "REGION" in title else title
        return ("Préfets de département", longest(where, departments) or longest(org, departments))
    if re.match(r"RECT(EUR|RICE)\b", title) and "DELEGUE" not in title:
        where = title.split("ACADEMIE", 1)[-1] if "DE L ACADEMIE" in title or "REGION" not in title else title
        return ("Recteurs d'académie", longest(where, academies) or longest(org, academies))
    if re.match(r"AMBASSAD(EUR|RICE)\b", title) and not re.search(r"DELEGUE|REPRESENTANT PERMANENT", title):
        return ("Ambassadeurs", longest(title, embassies) or longest(org, embassies))
    if re.match(r"(CHEF(FE)? DE SERVICE )?(DIRECT(EUR|RICE)|DELEGUEE?)\b", title) and not re.search(r"ADJOINT|CABINET|PROJET", title) and not re.search(r"SOUS DIRECT|REGION|DEPARTEMENT", title):
        said = (f"{heads(row['title'])} ", f"{heads(row['title'])} {org.replace('ADMINISTRATION CENTRALE ', '')} ")
        named = max(((len(name), one) for name, one in by_name.items() if said[0].strip() == name or len(name) > 8 and any(t.startswith(f"{name} ") for t in said)), default=(0, None))[1]
        if row["org_id"] in central or named:
            return ("Directeurs d'administration centrale", row["org_id"] if row["org_id"] in central else named)
    # Le chef d'une agence, pas celui d'un de ses services.
    if row["org_id"] in agencies and re.fullmatch(r"(PRESIDENTE? )?DIRECT(EUR|RICE)( GENERALE?)?( (DE L|DE LADITE|DE CETTE) AGENCE\b.*| PAR INTERIM.*)?", title):
        return ("Directeurs généraux d'agences", row["org_id"])


held = defaultdict(list)
for row in run("""SELECT e.id, e.person_id, e.title, e.org_id, o.name AS org, e.starts_on, e.ends_on, e.first_seen, e.last_seen,
        min(c.attributes->>'signé_le') FILTER (WHERE c.attributes->>'mesure' = 'nomination') AS named, max(c.attributes->>'signé_le') FILTER (WHERE c.attributes->>'mesure' = 'fin de fonctions') AS left_on,
        bool_or(c.source = 'jorf') AS official
    FROM live.episode e LEFT JOIN live.org o ON o.id = e.org_id JOIN live.episode_evidence v ON v.episode_id = e.id JOIN core.claim c ON c.id = v.claim_id
    WHERE e.title ~* '^(présidente?[ ,-]*)?(cheff?e? de service, )?(préf|rect|ambassad|direct|délégu)' GROUP BY e.id, o.name"""):
    if (key := post(row)) and key[1]:
        end = day(row["ends_on"]) or day(row["left_on"])
        # Une fonction seulement lue dans un annuaire vaut pour les jours où l'annuaire la donne.
        start = day(row["starts_on"]) or day(row["named"]) or (day(row["first_seen"]) if row["official"] != "t" else None)
        if not start and not end:
            continue
        held[key].append((start, end, day(row["last_seen"]) if not day(row["starts_on"]) and not row["named"] else None, row["person_id"]))

expected = {"Préfets de département": departments, "Recteurs d'académie": academies, "Ambassadeurs": embassies,
            "Directeurs d'administration centrale": central, "Directeurs généraux d'agences": agencies}
total, gaps = (TODAY - FROM).days, []
print("| Postes | Attendus | Avec au moins un titulaire | Jours couverts | dont nomination de plus de cinq ans |\n| --- | --- | --- | --- | --- |")
for kind, posts in expected.items():
    covered = aged = known = 0
    for name in posts:
        terms = sorted((t for t in held[(kind, name)] if t[0]), key=lambda t: t[0])
        # Une fin attestée sans nomination connue ne prouve que le jour de la fin.
        known += bool(terms)
        at, free = FROM, []
        for i, (start, end, seen, person) in enumerate(terms):
            # L'annuaire redit souvent un titulaire déjà nommé : il n'est pas son propre successeur.
            follower = next((t[0] for t in terms[i + 1:] if t[0] > start and t[3] != person), TODAY)
            until = min(end or seen or follower, TODAY)
            if until <= at or until <= start:
                continue
            if start > at:
                free.append((at, start))
            covered += (until - max(at, start)).days
            aged += max(0, (until - max(at, start + OLD)).days)
            at = until
        if at < TODAY:
            free.append((at, TODAY))
        label = posts[name] if kind.startswith("Directeurs") else name
        gaps += [((b - a).days, kind, label, a, b, len(terms)) for a, b in free]
    if posts:
        print(f"| {kind} | {len(posts)} | {known} | {100 * covered / total / len(posts):.0f} % | {100 * aged / max(covered, 1):.0f} % |")
print("\n| Trou | Poste | Du | Au | Titulaires connus |\n| --- | --- | --- | --- | --- |")
for days, kind, label, start, end, count in sorted(gaps, key=lambda g: (-g[0], g[1], g[2]))[:TOP]:
    print(f"| {days} jours | {label} ({kind.lower()}) | {start} | {end} | {count} |")
