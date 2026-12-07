# Consolidation du graphe Demotrack

Base de départ `d994e735`, intégration de la PR #34. Les qualifications comparent des périmètres et des versions de sources explicites.

1. Prouver la reprise automatique et bornée avec Neo4j et RabbitMQ. Corriger les dates, les mandats HATVP et les identifiants de carrière. Mesurer puis simplifier les requêtes de consolidation prioritaires.
2. Inventorier les schémas bruts, les clés officielles, la couverture et les restrictions de chaque source. Mesurer la baseline et exploiter les jointures vérifiées.
3. Étendre la génération et la réévaluation ciblée des candidats. Ne publier que les liens corroborés, revalidés avec leurs versions de preuve, révocables et compatibles avec les retraits.
4. Importer les collaborations des deux chambres, compléter les jointures parlementaires et HATVP et qualifier les fiches, la navigation, la recherche et les exports.
5. Rechercher d’abord les preuves juridiques présentes dans Neo4j. Généraliser BODACC et les notices, migrer les références individuelles dans les données, puis mesurer l’enrichissement, les secteurs et le backlog.
6. Mesurer les indicateurs avant et après sur des périmètres documentés. Valider les parcours indépendants, les plans Neo4j, les traces et les retraits. Livrer par PR revues et documenter les limites avec les preuves de qualification.

## Reprise des projections

- Garder le reçu transactionnel comme preuve de complétion, séparé du statut de l’outbox.
- Réserver chaque projection dans Neo4j et renouveler le bail pendant les traitements longs. Réconcilier par lots les confirmations anciennes sans reçu ni bail actif, avec des délais croissants et un compteur propre aux récupérations.
- Conserver les échecs définitifs et permettre la reprise manuelle par identifiant. Qualifier l’arrêt du broker et du worker, les doublons, le replay et la récupération après une panne sur la base de qualification.
