"""Répartit les tests entre plusieurs machines, puis contrôle le résultat.

  tests.py repartir <liste> <partie> <parties>  réglages de test pour cette partie
  tests.py bilan <dossier>                      bilan de toutes les parties

La liste vient de `dotnet test --list-tests`. Les tests du nouveau cœur vivent dans
l'espace de noms Demotrack.Tests.Core : aucun ne peut être ignoré.
"""
import os
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

CONNUS = Path(__file__).parent.parent / "echecs-connus.txt"


def lister(chemin):
    lignes = Path(chemin).read_text(encoding="utf-8").splitlines()
    return [ligne.strip() for ligne in lignes if ligne.startswith("    Demotrack.Tests.")]


def repartir(liste, partie, parties):
    methodes = sorted({test.split("(")[0] for test in lister(liste)})
    choisies = methodes[int(partie) - 1::int(parties)]
    if not choisies:
        sys.exit("Aucun test pour cette partie.")
    racine = ET.Element("RunSettings")
    reglages = ET.SubElement(racine, "RunConfiguration")
    ET.SubElement(reglages, "TestCaseFilter").text = "|".join(f"FullyQualifiedName={m}" for m in choisies)
    # Au-delà, les requêtes de l'ancien moteur dépassent leurs propres délais.
    ET.SubElement(ET.SubElement(racine, "xUnit"), "MaxParallelThreads").text = "2"
    print(ET.tostring(racine, encoding="unicode"))


def bilan(dossier):
    resultats = []
    for fichier in sorted(Path(dossier).rglob("*.trx")):
        resultats += [(r.get("testName"), r.get("outcome")) for r in ET.parse(fichier).getroot().iter()
                      if r.tag.endswith("}UnitTestResult")]
    listes = list(Path(dossier).rglob("liste.txt"))
    attendus = len(lister(listes[0])) if listes else 0
    ignores = sorted(nom for nom, issue in resultats if issue == "NotExecuted")
    coeur = [nom for nom in ignores if nom.startswith("Demotrack.Tests.Core.")]
    connus = {ligne for ligne in CONNUS.read_text(encoding="utf-8").splitlines() if ligne and not ligne.startswith("#")}
    if any(nom.startswith("Demotrack.Tests.Core.") for nom in connus):
        sys.exit("Un test du nouveau cœur ne peut pas être un échec connu.")
    echecs = sorted(nom for nom, issue in resultats if issue not in ("Passed", "NotExecuted"))
    nouveaux = [nom for nom in echecs if nom not in connus]
    lignes = [
        "### Tests",
        "",
        "| Prévus | Réussis | Échecs nouveaux | Échecs connus | Ignorés | Ignorés dans le nouveau cœur |",
        "| --- | --- | --- | --- | --- | --- |",
        f"| {attendus} | {sum(i == 'Passed' for _, i in resultats)} | {len(nouveaux)}"
        f" | {len(echecs) - len(nouveaux)} | {len(ignores)} | {len(coeur)} |",
        "",
        *(f"- échec nouveau : `{nom}`" for nom in nouveaux),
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


{"repartir": repartir, "bilan": bilan}[sys.argv[1]](*sys.argv[2:])
