# Consolidation des carrières

Base de travail `0de3b09`, intégrée par la PR #17. La PR #16 reste ouverte et son arbre est identique à celui de cette base.

1. Mesurer le graphe existant avec `Demotrack quality coverage`. Réutiliser les critères de publication et documenter les unités comptées, les dénominateurs et les dates présentes. Conserver le relevé initial avant de modifier les rapprochements.
2. Qualifier les identifiants et les preuves concordantes dans les sources officielles DILA, HATVP et JORF, puis dans les référentiels parlementaires et les notices. Étendre `IdentityLink` et la projection canonique par règles explicites. Vérifier les homonymes, les corrections, les retraits et le rejeu sur Neo4j et RabbitMQ.
3. Étendre la file de recherches d’employeurs aux faits professionnels HATVP. Confirmer les unités légales avec un identifiant attesté, conserver les résultats négatifs et faire remonter les liens juridiques vers les fiches et les recherches. Garder les organismes déclarés accessibles.
4. Déclencher des recherches de notices institutionnelles ciblées depuis les fonctions documentées. Réutiliser les échéances et les protections du worker. Vérifier les pièces, les extraits et la précision des dates, ainsi que l’indépendance des imports principaux.
5. Présenter les parcours multisources et les preuves sur les fiches. Vérifier l’accès inverse, les recherches métier et les exports sur les cas documentés.
6. Qualifier les lacunes JORF, HATVP, parlementaires, DECP et déontologiques sur des sources officielles. Vérifier les échéances, le rattrapage, les retraits et la télémétrie. Exécuter le même relevé de couverture, comparer les résultats et documenter les limites et coûts.

Le relevé couvre d’abord les faits visibles et distingue les fiches sources des personnes canoniques. Les sources HATVP conservent leur caractère déclaratif. Les postes dont le secteur est inconnu restent visibles et sont comptés séparément. Les contrôles de preuve et de rattachement sur les données stockées ont un périmètre distinct de la couverture publique.
