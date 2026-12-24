"""Compte ce que consomme le nouveau cœur et échoue au-delà du budget d'AGENTS.md.

  budget.py [racine du dépôt]

Le SQL est cherché dans les fichiers .sql et dans le C# de backend/Core.
"""
import os
import re
import sys
from pathlib import Path

# Tout le C# du cœur compte, sauf la collecte, la lecture des sources, l'API et le LLM.
HORS_BUDGET = {"Collect", "Reading", "Sources", "Api", "Llm"}
NOM = r'(?:IF\s+NOT\s+EXISTS\s+)?((?:"[^"]+"|[\w{}]+)(?:\.(?:"[^"]+"|[\w{}]+))*)'


def sans_commentaires(texte):
    texte = re.sub(r"/\*.*?\*/", " ", texte, flags=re.S)
    return re.sub(r"--[^\n]*", " ", texte)


def court(nom):
    return nom.split(".")[-1].strip('"').lower()


def compter(racine):
    coeur = Path(racine) / "backend" / "Core"
    fichiers = [f for f in sorted(coeur.rglob("*")) if f.suffix in {".sql", ".cs"} and not {"bin", "obj"} & set(f.parts)]
    sql = "\n;\n".join(sans_commentaires(f.read_text(encoding="utf-8")) for f in fichiers)
    options = re.I | re.S

    tables = {court(n) for n in re.findall(rf"\bCREATE\s+(?:UNLOGGED\s+)?TABLE\s+{NOM}", sql, options)}
    fonctions = re.findall(r"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:FUNCTION|PROCEDURE)\b", sql, options)
    declencheurs = re.findall(r"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:CONSTRAINT\s+|EVENT\s+)?TRIGGER\b", sql, options)
    corps = {court(nom): requete for nom, requete in re.findall(
        rf"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:TEMP(?:ORARY)?\s+)?(?:RECURSIVE\s+)?(?:MATERIALIZED\s+)?VIEW\s+{NOM}(.*?);", sql, options)}
    sur_vues = [vue for vue, requete in corps.items()
                if any(re.search(rf"\b{re.escape(autre)}\b", requete, re.I) for autre in corps if autre != vue)]
    lignes = sum(len(f.read_text(encoding="utf-8").splitlines()) for f in fichiers
                 if f.suffix == ".cs" and not HORS_BUDGET & set(f.relative_to(coeur).parts[:-1]))
    return [
        ("Tables", len(tables), 25),
        ("Fonctions SQL", len(fonctions), 0),
        ("Déclencheurs", len(declencheurs), 0),
        ("Vues sur des vues", len(sur_vues), 0),
        ("Lignes de C# pour rapprocher, construire et publier", lignes, 3000),
    ]


if __name__ == "__main__":
    compteurs = compter(sys.argv[1] if len(sys.argv) > 1 else ".")
    tableau = ["### Budget de complexité", "", "| Compteur | Valeur | Limite |", "| --- | --- | --- |",
               *(f"| {nom} | {valeur}{' ❌' if valeur > limite else ''} | {limite} |" for nom, valeur, limite in compteurs)]
    print("\n".join(tableau))
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as resume:
            resume.write("\n".join(tableau) + "\n")
    if "GITHUB_OUTPUT" in os.environ:
        abreges = ("tables", "fonctions", "déclencheurs", "vues sur vues", "lignes C#")
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as sortie:
            sortie.write("resume=" + " · ".join(
                f"{abrege} {valeur}/{limite}" for abrege, (_, valeur, limite) in zip(abreges, compteurs)) + "\n")
    depasses = [nom for nom, valeur, limite in compteurs if valeur > limite]
    if depasses:
        sys.exit("Budget dépassé : " + ", ".join(depasses) + ". L'accord d'Armel est nécessaire avant d'écrire le code.")
