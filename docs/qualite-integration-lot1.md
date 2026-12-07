# Qualification intégrée des premières corrections

La branche locale `qualification/demotrack-goal-lot1` réunit les PR [#35](https://github.com/armeldemarsac92/demotrack/pull/35), [#36](https://github.com/armeldemarsac92/demotrack/pull/36), [#37](https://github.com/armeldemarsac92/demotrack/pull/37), [#38](https://github.com/armeldemarsac92/demotrack/pull/38) et [#39](https://github.com/armeldemarsac92/demotrack/pull/39). Les vérifications portent sur une installation locale dédiée, avec Neo4j 5.26.34 et RabbitMQ 4.4.1.

Le raccord des deux lectures de carrière réutilise la jointure optionnelle à l’organisme dans le parcours canonique. Les mandats HATVP sans organisme restent ainsi visibles sur la fiche source et la fiche consolidée. La sélection des positions reste bornée aux documents des membres du groupe canonique.

| Vérification | Mesure |
|---|---|
| Compilation combinée | Zéro erreur et zéro avertissement. |
| Projection HATVP de la même archive | 17 112 mandats sans secteur et sans organisme, reçu de projection enregistré. |
| Projection de l’Assemblée nationale | 657 acteurs, 400 organes et 19 396 mandats, reçu de projection enregistré. |
| Corroboration HATVP et Assemblée | 1 574 références dans l’index, 16 demandées et 16 XML lus pendant un cycle de qualification. Le graphe contient 13 personnes canoniques dont une identité source possède au moins un mandat restant sans organisme. |
| Parcours et explorateur | Un parcours source et deux parcours canoniques vérifiés avec des mandats sans organisme et leurs preuves. L’explorateur de la fiche source renvoie les voisins connus. |
| Jointure DILA et marchés | Cinq versions de marché de l’établissement attesté dans la réponse de l’API combinée. |
| Retraits et purge après intégration du correctif de la PR #38 | Deux scénarios ciblés. La purge HATVP a conservé le second mandat attesté et la purge par référence biographique partagée a supprimé les deux expériences rattachées. |

Avant les deux scénarios de purge synthétiques, `quality coverage` a relevé 17 886 identités sources avec parcours, 13 personnes canoniques multisources sur 13, et 100 311 positions visibles. Il a compté huit positions contradictoires, zéro position visible sans localisateur et zéro position stockée sans document. Le périmètre couvre les photographies DILA, HATVP et Assemblée, les preuves parlementaires vérifiées et deux éditions DECP. Ce relevé d’intégration sert de base pour ce périmètre.

Une transaction de lecture canonique a été observée en cours après 27 secondes. Une consultation ultérieure du même parcours a répondu en 214 ms. La cause de l’écart et le débit à froid restent à profiler.
