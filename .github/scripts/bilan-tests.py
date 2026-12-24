"""Affiche le bilan d'un fichier TRX. Échoue si un test du nouveau cœur est ignoré.

Les tests du nouveau cœur vivent dans l'espace de noms Demotrack.Tests.Core.
"""
import os
import sys
import xml.etree.ElementTree as ET

racine = ET.parse(sys.argv[1]).getroot()
resultats = [(r.get("testName"), r.get("outcome")) for r in racine.iter() if r.tag.endswith("}UnitTestResult")]
ignores = sorted(nom for nom, issue in resultats if issue == "NotExecuted")
coeur = [nom for nom in ignores if nom.startswith("Demotrack.Tests.Core.")]

lignes = [
    "### Tests",
    "| Réussis | Échoués | Ignorés | Ignorés dans le nouveau cœur |",
    "| --- | --- | --- | --- |",
    f"| {sum(i == 'Passed' for _, i in resultats)} | {sum(i == 'Failed' for _, i in resultats)} | {len(ignores)} | {len(coeur)} |",
    *(f"- ignoré : `{nom}`" for nom in ignores),
]
print("\n".join(lignes))
if "GITHUB_STEP_SUMMARY" in os.environ:
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as resume:
        resume.write("\n".join(lignes) + "\n")
if not resultats:
    sys.exit("Aucun test exécuté.")
if coeur:
    sys.exit("Un test du nouveau cœur est ignoré.")
