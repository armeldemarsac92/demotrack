# Couverture des parcours professionnels

## Relevé initial du 6 décembre 2026

Le relevé a été pris à 18 h 53 UTC sur le volume Neo4j local `demotrack_neo4j-data`, avant les nouveaux rapprochements. La commande `dotnet Demotrack.dll quality coverage` renvoie un relevé JSON en lecture seule. Chaque exécution indique sa date, les importations de votes retenues et les dates de publication connues des pièces actives.

| Indicateur | Avant consolidation |
|---|---:|
| Identités sources visibles avec une fonction ou une mesure nominative | 20 745 |
| Personnes canoniques visibles | 0 |
| Personnes consolidées entre sources | 0 |
| Fiches sources avec un parcours documenté | 19 834 |
| Fiches sources avec plusieurs expériences | 8 275 |
| Parcours avec expériences de plusieurs sources | 0 |
| Expériences visibles avec localisateur | 113 609 |
| Fiches sources avec au moins une expérience publique et une expérience privée | 2 |
| Parcours canoniques publics et privés | 0 |
| Fiches sources avec des expériences publique puis privée, dans un ordre attesté | 0 |
| Fiches sources avec des expériences privée puis publique, dans un ordre attesté | 0 |
| Fiches sources relevant d’une responsabilité publique avec une expérience terminée avant le relevé | 7 228 / 19 580 |
| Affectations nominatives DILA visibles | 11 086 |
| Affectations DILA incluses dans un parcours canonique multisource | 0 / 11 086 |
| Fiches sources avec une expérience tirée d’une notice institutionnelle | 2 / 19 834 |
| Organisations sources visibles, hors rubriques d’annuaire | 121 174 |
| Organisations sources avec identité juridique confirmée | 1 / 121 174 |
| Employeurs au secteur privé attesté avec identité juridique confirmée | 0 / 2 |
| Organismes HATVP liés à des expériences au secteur indéterminé | 49 772 |
| Groupes de mentions au nom identique | 2 946 |
| Mentions dans ces groupes | 7 529 |
| Mesures JORF visibles | 911 |
| Positions de vote AN sans acteur résolu | 90 001 / 1 519 969 |
| Positions de vote Sénat sans acteur résolu | 0 / 1 730 088 positions avec scrutin |
| Positions visibles avec une preuve sans localisateur | 0 |
| Positions stockées sans document | 0 |
| Décisions stockées sans document | 0 |
| Positions visibles aux dates contradictoires | 4 |

Une fiche source correspond à une affectation, une déclaration, une référence parlementaire ou une mention dans un acte selon son origine. Plusieurs fiches peuvent concerner une même personne. Les groupes sont recalculés à partir du nom dans le graphe, avec casse et espaces périphériques neutralisés. Ils signalent des candidats à examiner, y compris les homonymes.

Les parcours comptent des positions distinctes avec une pièce active et un localisateur. Leur secteur provient de la preuve ou de la position. Le dénominateur des responsabilités publiques comprend les fiches DILA et les fiches comportant au moins une fonction explicitement publique. Pour mesurer l’ordre des expériences, la date de fin la plus tardive permise par la preuve doit précéder le premier jour possible de l’expérience suivante. Les activités HATVP au secteur indéterminé restent comptées dans leur catégorie. Les contrôles de positions et décisions sans document incluent aussi les lignes stockées hors de la photographie courante.

Le relevé DILA par organisme et intitulé de fonction couvre 6 338 organismes où figurent des affectations nominatives et 2 445 intitulés distincts. Il conserve les libellés de l’annuaire et compte 10 769 couples organisme–intitulé.

Les 911 mesures JORF visibles sont publiées entre le 1ᵉʳ janvier 2025 et le 5 décembre 2026 et attestées dans 24 des 56 archives actives. Les dates de publication des archives vont du 8 novembre au 6 décembre 2026. Le stock historique de 6 848 mesures a été qualifié séparément. La personne canonique du précédent rapport a également été vérifiée sur une qualification distincte. [Rapport de qualification des imports](qualite.md)

Les pièces actives datées comprennent deux notices biographiques publiées en 2024, trois déports publiés de novembre 2025 à mars 2026, deux éditions DECP publiées en décembre 2026, la photographie DILA et le registre du lobbying du 6 décembre 2026. Le relevé conserve aussi les dates disponibles des référentiels, scrutins et amendements des deux chambres. Les documents HATVP actifs sans date de publication conservent une date inconnue.

Le relevé de votes porte sur les importations correspondant aux documents actuellement projetés. Le Sénat a fourni 9 732 positions supplémentaires dont le scrutin était absent. Ces lignes sont comptées comme positions sans scrutin.
