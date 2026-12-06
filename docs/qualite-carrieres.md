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

## Rapprochements DILA et Journal officiel

Sur le volume du relevé initial, la règle a retenu 63 rapprochements parmi 219 affectations examinées en lecture seule. La qualification de bout en bout a utilisé une copie séparée, avec l’export DILA du 6 décembre et le stock JORF historique 1990–2026. Le worker a accepté et projeté 130 liens entre sources sur cette copie. L’import du Sénat et des notices a également projeté un lien selon la règle antérieure. Le périmètre JORF de cette copie couvre davantage d’années que celui du relevé initial.

Une affectation doit citer l’acte officiel. La clause de nomination doit établir la même personne, la même fonction et le même organisme, avec une date d’effet explicite compatible avec la photographie DILA. Les formes originales et les localisateurs sont conservés. Une autre fonction citée dans le segment, une correction contradictoire du même article ou une fin de fonctions incompatible peut écarter le rapprochement. Le worker réévalue les affectations concernées à partir des archives actives et vérifie leur version avant de valider le lien. La date d’effet est affichée sur l’acte et la fonction DILA conserve sa date d’observation.

La fiche de la direction générale des étrangers en France donne accès à l’affectation DILA et à la nomination effective le 8 décembre 2025. Les deux pièces restent consultables. Un contrôle documentaire ciblé a aussi examiné des directions, une sous-direction et des cabinets sur plusieurs années, dont des noms composés. [Acte de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052858839) · [Autre exemple en sous-direction](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987651)

Le contre-exemple du service DILA 6306 illustre la portée de l’extraction. Deux affectations citent le même arrêté. La base a extrait la cessation de fonctions de Pierre-Marie Fromion qui figure à l’article 1. Elle a laissé sans rapprochement la mention de Jean-Baptiste Kerveillant. L’article 2 nomme pourtant les deux personnes à de nouvelles fonctions, sous une forme collective que l’extracteur ne reconnaît pas encore. Le contrôle porte sur les preuves effectivement extraites. [Arrêté de référence](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987678)

## Déclarations HATVP et acteurs parlementaires

L’index HATVP fournit l’identifiant du parlementaire transmis par son institution. Le fichier individuel désigné par l’index fournit l’UUID et la version de sa déclaration. La règle exige ce couple exact dans la photographie HATVP active, le même acteur dans le référentiel parlementaire actif et des noms concordants. L’index, le localisateur de ligne et les pièces de la déclaration restent rattachés au lien. Une association en conflit est écartée. [Notice des données ouvertes de la HATVP](https://www.hatvp.fr/wordpress/wp-content/uploads/2017/07/notice-open-data.pdf)

Les deux premiers lots de qualification ont lu 48 XML officiels parmi 1 574 références éligibles. Ils ont projeté 37 liens concernant 26 acteurs de l’Assemblée et 11 du Sénat. Une fiche de chaque chambre a été ouverte avec les fonctions issues des deux sources et les localisateurs des preuves. Les activités HATVP conservent leur caractère déclaratif.

Le relevé des XML a aussi montré que « Département d’élection » désigne un champ du formulaire. La nouvelle dérivation a remplacé la photographie issue des mêmes octets. Elle publie 52 460 activités professionnelles et 258 mandats dont la valeur désigne un organisme. Le titre du mandat et sa référence restent attachés à la déclaration. Le second import de la même version a conservé la photographie. [Export global officiel](https://www.hatvp.fr/livraison/merge/declarations.xml)

## Nominations collectives dans les cabinets

L’extraction JORF reconnaît une introduction de nomination collective à un cabinet et les mentions nominatives qui la suivent. Chaque nomination conserve le passage individuel, le passage commun et leurs deux localisateurs. Une date d’effet explicite dans la mention individuelle prévaut. À défaut, la version 3 reprend une date d’effet non ambiguë dans l’introduction commune.

La redérivation de la même archive officielle couvrant 1990–2026 a produit 10 100 mesures contre 6 848, dont 3 252 nominations collectives. Neo4j conserve une seule dérivation active du stock, avec les anciens permaliens documentaires consultables. La projection restitue les deux nominations de l’article 2 du cas ci-dessus, avec des prises d’effet distinctes le 28 novembre et le 1ᵉʳ décembre 2025. La cessation de fonctions de l’article 1 reste visible. [Archive historique officielle](https://echanges.dila.gouv.fr/OPENDATA/JORF/Freemium_jorf_global_20261108-140000.tar.gz) · [Arrêté de référence](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987678)

Le contrôle des dates a retrouvé les quinze nominations au 6 octobre 2025 dans un arrêté et, dans un autre, douze prises d’effet au 12 janvier 2024 ainsi qu’une exception explicite au 18 janvier 2024. Les deux localisateurs ainsi que les identifiants des 28 mesures sont conservés. [Arrêté d’octobre 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052372956) · [Arrêté de janvier 2024](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000048991170)
