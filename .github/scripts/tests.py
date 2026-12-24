"""Répartit les tests entre plusieurs machines, puis contrôle le résultat.

  tests.py repartir <liste> <partie> <parties>  réglages de test pour cette partie
  tests.py rejouer <resultats.trx>              réglages pour le second essai, vide si inutile
  tests.py bilan <dossier>                      bilan de toutes les parties

La liste vient de `dotnet test --list-tests`. Les tests du nouveau cœur vivent dans
l'espace de noms Demotrack.Tests.Core : aucun ne peut être ignoré, rejoué ni déclaré en échec connu.

L'ancien moteur limite des requêtes à deux secondes, trop peu sur une machine chargée :
ses échecs sont rejoués une fois, un par un. Un vrai défaut échoue deux fois.
"""
import os
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

CONNUS = Path(__file__).parent.parent / "echecs-connus.txt"


def lister(chemin):
    lignes = Path(chemin).read_text(encoding="utf-8").splitlines()
    return [ligne.strip() for ligne in lignes if ligne.startswith("    Demotrack.Tests.")]


def lire(trx):
    return [(r.get("testName"), r.get("outcome")) for r in ET.parse(trx).getroot().iter()
            if r.tag.endswith("}UnitTestResult")]


def du_coeur(nom):
    return nom.startswith("Demotrack.Tests.Core.")


def echecs_connus():
    connus = {ligne for ligne in CONNUS.read_text(encoding="utf-8").splitlines() if ligne and not ligne.startswith("#")}
    if any(map(du_coeur, connus)):
        sys.exit("Un test du nouveau cœur ne peut pas être un échec connu.")
    return connus


def reglages(methodes, paralleles):
    racine = ET.Element("RunSettings")
    ET.SubElement(ET.SubElement(racine, "RunConfiguration"), "TestCaseFilter").text = "|".join(
        f"FullyQualifiedName={m}" for m in methodes)
    ET.SubElement(ET.SubElement(racine, "xUnit"), "MaxParallelThreads").text = str(paralleles)
    print(ET.tostring(racine, encoding="unicode"))


def repartir(liste, partie, parties):
    methodes = sorted({test.split("(")[0] for test in lister(liste)})[int(partie) - 1::int(parties)]
    if not methodes:
        sys.exit("Aucun test pour cette partie.")
    reglages(methodes, 2)


def rejouer(trx):
    connus = echecs_connus()
    methodes = sorted({nom.split("(")[0] for nom, issue in lire(trx)
                       if issue == "Failed" and nom not in connus and not du_coeur(nom)})
    if methodes:
        reglages(methodes, 1)


def bilan(dossier):
    connus = echecs_connus()
    premiers, seconds = [], {}
    for fichier in sorted(Path(dossier).rglob("*.trx")):
        if fichier.stem.endswith("-bis"):
            seconds.update(lire(fichier))
        else:
            premiers += lire(fichier)
    repeches = sorted(nom for nom, issue in premiers
                      if issue == "Failed" and seconds.get(nom) == "Passed" and not du_coeur(nom))
    resultats = [(nom, "Passed" if nom in repeches else issue) for nom, issue in premiers]
    listes = list(Path(dossier).rglob("liste.txt"))
    attendus = len(lister(listes[0])) if listes else 0
    ignores = sorted(nom for nom, issue in resultats if issue == "NotExecuted")
    coeur = [nom for nom in ignores if du_coeur(nom)]
    echecs = sorted(nom for nom, issue in resultats if issue not in ("Passed", "NotExecuted"))
    nouveaux = [nom for nom in echecs if nom not in connus]
    lignes = [
        "### Tests",
        "",
        "| Prévus | Réussis | dont au second essai | Échecs nouveaux | Échecs connus | Ignorés | Ignorés dans le nouveau cœur |",
        "| --- | --- | --- | --- | --- | --- | --- |",
        f"| {attendus} | {sum(i == 'Passed' for _, i in resultats)} | {len(repeches)} | {len(nouveaux)}"
        f" | {len(echecs) - len(nouveaux)} | {len(ignores)} | {len(coeur)} |",
        "",
        *(f"- échec nouveau : `{nom}`" for nom in nouveaux),
        *(f"- réussi au second essai : `{nom}`" for nom in repeches),
        *(f"- échec connu : `{nom}`" for nom in echecs if nom in connus),
        *(f"- ignoré : `{nom}`" for nom in ignores),
    ]
    print("\n".join(lignes))
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as resume:
            resume.write("\n".join(lignes) + "\n")
    if not attendus or len(resultats) != attendus:
        sys.exit(f"{len(resultats)} résultats pour {attendus} tests prévus.")
    if nouveaux:
        sys.exit(f"{len(nouveaux)} test(s) en échec.")
    if coeur:
        sys.exit("Un test du nouveau cœur est ignoré.")


{"repartir": repartir, "rejouer": rejouer, "bilan": bilan}[sys.argv[1]](*sys.argv[2:])
