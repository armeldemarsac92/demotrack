# Plan d’implémentation Demotrack

**Objectif.** Permettre l’exploration de l’État français et des parcours et relations professionnelles que des documents permettent d’établir.

**Architecture.** L’API ASP.NET Core et le worker partagent une image. Neo4j Community conserve les preuves, le journal, l’outbox et les projections. RabbitMQ assure la livraison. Next.js consulte l’API de lecture. Compose lance les cinq services sur un réseau local.

**Mandat.** Plateforme citoyenne de transparence institutionnelle française.

## Décisions

- Utiliser un export complet DILA, traiter les lignes par lots et publier une photographie en changeant un pointeur après validation. Chaque photographie demeure identifiable dans le graphe. La disparition d’une affectation renseigne la couverture de la nouvelle photographie, sans dater la fin d’une fonction.
- Garder des identifiants propres à chaque source. Comparer les noms pour suggérer un examen et exiger une corroboration professionnelle pour établir un lien réversible. Un SIREN attesté permet de résoudre une personne morale, en tenant compte du rôle et de la période documentés.
- Stocker les faits normalisés et les références aux documents. Éviter la persistance des archives brutes contenant des informations hors périmètre. Limiter les données affichées à des champs professionnels explicitement mappés.
- Limiter les opérations d’entretien à la CLI, conserver les motifs et appliquer les retraits avant toute republication. Lier l’accès public à la validation du cadre juridique.

## Lots

- [x] **0. Socle.** Dans `backend/`, configurer .NET LTS, le driver Neo4j, OpenAPI et OpenTelemetry. Dans `compose.yaml` et `.env.example`, définir les services locaux et l’accès à la base. Vérifier la connexion à Neo4j, le démarrage et le statut HTTP.
- [x] **1. DILA.** Valider le ZIP officiel, mapper les services, les affectations et les liens hiérarchiques, puis publier après contrôle. Vérifier les volumes dans le graphe, les documents et localisateurs par HTTP et la stabilité du graphe au second import.
- [x] **2. JORF.** Valider le stock à partir de 1990 dans le périmètre des règles d’extraction. Distinguer dates de publication, d’effet et d’observation. Suivre la couverture et rattraper les incréments.
- [x] **3. Parcours déclarés.** Publier les expériences de l’export HATVP courant et faire appliquer ses dépublications. Vérifier les preuves et les SIREN attestés. Conserver en revue les employeurs qui restent à résoudre.
- [x] **4. Consultation.** Livrer recherche, export, annuaire, fiches, chronologie et voisinage. Vérifier l’accès aux preuves et au parcours consolidé sur ordinateur et mobile. Afficher la fraîcheur et les lacunes.
- [x] **5. Enrichissement.** Qualifier les avis HATVP, les déports, les notices et les pistes Wikidata. Tester l’entrée CADA sur une pièce officielle. Documenter l’accès INPI comme prérequis externe.
- [x] **6. Exercice du pouvoir.** Publier le lobbying, les scrutins et les amendements des deux chambres. Distinguer les réponses individuelles et les catégories déclarées.
- [x] **7. Commande publique.** Importer les DECP par lots. Conserver les versions, les preuves et les identifiants documentés des parties.
- [x] **8. Livraison.** Préparer une PR intégrée et les procédures d’exploitation. Vérifier idempotence, retraits, provenance, reprise et reconstruction sur les données officielles.

Les preuves et restrictions de chaque étape sont reprises dans le [rapport de qualification](../../qualite.md). Le [cadre de publication](../../exploitation.md#cadre-à-valider-avant-publication) reste à établir avant ouverture publique.
