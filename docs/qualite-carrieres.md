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

Lors du relevé initial, deux affectations du service DILA 6306 citaient le même arrêté. La base reconnaissait la cessation de fonctions de l’article 1 et laissait sans rapprochement la mention de Jean-Baptiste Kerveillant. L’article 2 nomme les deux personnes à de nouvelles fonctions. La redérivation des nominations collectives présentée ci-dessous a ensuite restitué ces deux mesures. [Arrêté de référence](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987678)

## Déclarations HATVP et acteurs parlementaires

L’index HATVP fournit l’identifiant du parlementaire transmis par son institution. Le fichier individuel désigné par l’index fournit l’UUID et la version de sa déclaration. La règle exige ce couple exact dans la photographie HATVP active, le même acteur dans le référentiel parlementaire actif et des noms concordants. L’index, le localisateur de ligne et les pièces de la déclaration restent rattachés au lien. Une association en conflit est écartée. [Notice des données ouvertes de la HATVP](https://www.hatvp.fr/wordpress/wp-content/uploads/2017/07/notice-open-data.pdf)

Les deux premiers lots de qualification ont lu 48 XML officiels parmi 1 574 références éligibles. Ils ont projeté 37 liens concernant 26 acteurs de l’Assemblée et 11 du Sénat. Une fiche de chaque chambre a été ouverte avec les fonctions issues des deux sources et les localisateurs des preuves. Les activités HATVP conservent leur caractère déclaratif.

Le relevé des XML a aussi montré que « Département d’élection » désigne un champ du formulaire. La nouvelle dérivation a remplacé la photographie issue des mêmes octets. Elle publie 52 460 activités professionnelles et 258 mandats dont la valeur désigne un organisme. Le titre du mandat et sa référence restent attachés à la déclaration. Le second import de la même version a conservé la photographie. [Export global officiel](https://www.hatvp.fr/livraison/merge/declarations.xml)

## Nominations collectives dans les cabinets

L’extraction JORF reconnaît une introduction de nomination collective à un cabinet et les mentions nominatives qui la suivent. Chaque nomination conserve le passage individuel, le passage commun et leurs deux localisateurs. Une date d’effet explicite dans la mention individuelle prévaut. À défaut, l’extracteur reprend une date d’effet non ambiguë dans l’introduction commune.

La redérivation de la même archive officielle couvrant 1990–2026 a produit 10 100 mesures contre 6 848, dont 3 252 nominations collectives. Neo4j conserve une seule dérivation active du stock, avec les anciens permaliens documentaires consultables. La projection restitue les deux nominations de l’article 2 du cas ci-dessus, avec des prises d’effet distinctes le 28 novembre et le 1ᵉʳ décembre 2025. La cessation de fonctions de l’article 1 reste visible. [Archive historique officielle](https://echanges.dila.gouv.fr/OPENDATA/JORF/Freemium_jorf_global_20261108-140000.tar.gz) · [Arrêté de référence](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987678)

Le contrôle des dates a retrouvé les quinze nominations au 6 octobre 2025 dans un arrêté et, dans un autre, douze prises d’effet au 12 janvier 2024 ainsi qu’une exception explicite au 18 janvier 2024. Les deux localisateurs ainsi que les identifiants des 28 mesures sont conservés. [Arrêté d’octobre 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052372956) · [Arrêté de janvier 2024](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000048991170)

## Délégations de signature et maintiens en détachement

L’extraction JORF reconnaît les délégations qui nomment le bénéficiaire et définissent la portée de son pouvoir de signer dans la même clause. Elle lit aussi les entrées simples d’une liste numérotée que précède une clause commune définissant la portée de la délégation. Chaque entrée garde les deux passages et leurs localisateurs. Les passages réunissant plusieurs bénéficiaires, les portées réparties dans des alinéas séparés, les délégations conditionnelles ou pronominales, les attributions relatives à une fonction et les simples signatures restent hors de cette règle. [Délégation à la DILA](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052340164) · [Délégation aux services du Premier ministre](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052177510) · [Liste du ministère de la Justice](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050055609) · [Délégation dont la portée occupe deux alinéas](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050479218#JORFARTI000050479240) · [Décret d’attributions](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050330553)

Le maintien en détachement exige à la fois un acte portant maintien et une clause qui nomme la personne maintenue. La clause d’Anissia Morel conserve la durée de deux ans et la prise d’effet du 1ᵉʳ septembre 2025. L’arrêté a été signé le 26 août et publié le 28 août. La date d’effet provient de la clause qui prononce la mesure et reste inconnue si elle est absente, invalide ou ambiguë. Les placements initiaux en détachement et les réintégrations relèvent d’autres actes. [Arrêté de maintien](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052143740)

Sur les XML officiels de cet échantillon, la version 6 retrouve 19 mesures auparavant manquées, dont deux délégations individuelles, seize délégations nominatives simples et un maintien. Les deux articles du ministère de la Justice comptent 51 bénéficiaires répartis dans 33 entrées. L’extraction retient les 16 bénéficiaires des entrées simples et omet les 35 bénéficiaires des 17 entrées qui réunissent plusieurs personnes. Les cinq articles du décret d’attributions ne produisent aucune mesure individuelle. Le contrôle porte sur ces formulations et sur les identifiants des mesures existantes dans une archive quotidienne de référence.

La lecture du stock officiel du 8 novembre 2026 dans les fenêtres 1990–2012 et 2013–2026 a fourni 38 880 identifiants distincts. Elle conserve les 10 347 mesures de la version 5 et ajoute 28 380 délégations de signature et 153 maintiens en détachement.

La lecture complète du même fichier estime les jointures et extraits conservés à 338 Mio. Le plafond de ces données passe de 256 à 384 Mio. Le pic résident du processus de qualification était d’environ 1,13 Gio. La commande d’import complète a extrait 38 880 mesures. RabbitMQ a livré l’événement, puis Neo4j a projeté 38 879 décisions. Une nomination précédemment purgée est restée absente.

Sur ce stock, la requête de rapprochement DILA–JORF a d’abord dépassé le plafond transactionnel de Neo4j. Elle regroupe désormais les affectations avant de joindre les références de l’archive. La réconciliation complète a trouvé 216 rapprochements corroborés et remis 139 validations au worker, dont des mises à jour de preuves existantes. L’API a restitué la fiche à trois sources de Laurent Panifous avec la preuve JORF de la version 6. Le worker planifié a ensuite terminé son contrôle sans nouvelle validation. Un rejeu de l’événement JORF de la version 5 a été classé comme remplacé. L’API a continué de servir la version 6.

La revue indépendante a identifié une date d’effet suivie d’une mention « en qualité de » que la version 6 laissait vide. La version 7 restitue le 6 janvier 2025 comme prise d’effet du maintien de Joachim Bendavid. L’arrêté a été signé le 4 avril et publié le 6 avril 2025. Le nouvel import complet du même fichier a conservé les 38 879 identifiants projetés. La comparaison entre les deux éditions retrouve une date d’effet complétée et aucune date précédemment renseignée modifiée. Après cette projection, le worker planifié a réévalué automatiquement les identités. L’API a restitué la fiche à trois sources de Laurent Panifous avec la preuve JORF de la version 7. [Arrêté de maintien du 4 avril 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000051430637)

La revue du PR a relevé le cas d’une date placée immédiatement après « en détachement ». Le test ciblé restitue cette date et celle précédant « en qualité de ». Il laisse les dates invalides et les clauses comportant deux dates sans valeur d’effet. Le stock qualifié ne comporte pas de maintien ou de délégation individuelle avec cette date placée immédiatement après l’opération.

## Scrutins historiques de l’Assemblée nationale

Le référentiel AMO20 inclut les députés sortis de la législature courante et les mandats parlementaires qui leur sont rattachés. Le fichier contient les identifiants correspondant aux 90 001 positions initialement sans acteur. Sur la copie de qualification, la projection finale relie les 1 519 969 positions des 10 362 scrutins à un acteur exact, avec zéro position sans acteur ou sans scrutin. Le référentiel projeté comprend 657 acteurs et 19 396 mandats. [Export officiel de l’Assemblée nationale](https://data.assemblee-nationale.fr/acteurs/deputes-en-exercice)

Pour le scrutin VTANR5L17V2657, la route de consultation restitue un vote « pour » avec le mandat PM842426 et le localisateur d’origine. Les positions pour lesquelles un futur export ne donne pas d’acteur correspondant sont conservées à l’intérieur de la projection pour ce jeu de données. Le flux de consultation présente les positions dont l’attribution est attestée.

## Employeurs, recherche et exports

Une fiche d’organisation donne accès aux fonctions attestées par ses sources. Quand le même SIREN est attesté pour deux fiches d’unité légale et que le registre courant autorise la diffusion, la recherche inclut les fonctions attribuées aux deux identités sources. Les résultats conservent la fiche d’origine, les preuves d’attribution et la référence juridique.

Le worker rattache les mentions actives aux recherches par nom et enregistre la date, la requête et la raison du résultat. Un candidat est marqué `awaiting-evidence`, plusieurs `ambiguous`, et aucune réponse exploitable `no-match`. Les deux premiers états attendent un changement des mentions professionnelles actives pour relancer la recherche. Un changement du fichier HATVP qui conserve les mêmes fonctions laisse ces recherches en attente. Un résultat vide est repris au plus trois fois à trente jours d’intervalle pour le même ensemble de mentions. Les anciennes recherches adoptent comme référence les mentions actives lors de leur premier passage avec cette version. [API Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises)

Sur la première copie de qualification, vingt SIREN déjà attestés ont été vérifiés auprès du fournisseur et vingt-deux organisations ont été juridiquement résolues. Les trois organismes privés de ce relevé étaient sans SIREN suffisamment corroboré.

La présidence de Monique Barbut de janvier 2021 à 2023 est le premier rattachement privé qualifié ensuite. Sa notice ministérielle désigne explicitement WWF France et le Fonds mondial pour la nature France comme un même organisme. L’article 1 de la décision SOCC0710167S identifie la fondation par le SIREN 302518667 dans le cadre de l’agrément de missions de service civil volontaire. Le dépôt DILA des comptes clos le 30 juin 2022 atteste le même SIREN et la dénomination légale pendant la période de présidence. La fiche de la fondation, la liste de ses fonctions et les exports de carrière exposent leurs localisateurs distincts avec la réponse du registre. La fonction est qualifiée de présidence, avec le type « direction ». [Notice ministérielle](https://www.ecologie.gouv.fr/monique-barbut) · [Décision publiée au Journal officiel](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000275268) · [Bulletin officiel, p. 267](https://travail-emploi.gouv.fr/sites/travail-emploi/files/2024-08/TRE_20070002_0010_s000.pdf#page=267) · [Dépôt DILA](https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records/8d8e3028294429936384ce2891a4b2d5c8c2471c) · [Avis INSEE](https://api-avis-situation-sirene.insee.fr/identification/pdf/30251866700068)

La référence au Bulletin est une lecture éditoriale de l’acte publié. Chaque collecte de la notice vérifie le dépôt DILA par son identifiant et exige une réponse unique, la même unité légale et une clôture comprise dans la période de la fonction. Si le dépôt devient indisponible ou contradictoire, la prochaine photographie conserve la fonction documentée seule. Une preuve active donne la priorité au rafraîchissement par SIREN. La recherche par nom redevient éligible si cette preuve disparaît. La publication du rattachement dépend de la projection du registre et de l’autorisation de diffusion courante. Le retrait du passage biographique ou de l’une des pièces qui attestent le SIREN écarte le rattachement, y compris après reconstruction. Le retrait d’une pièce d’identification seule laisse la présidence consultable. La collecte conserve uniquement les métadonnées nécessaires du dépôt et la référence à l’acte. [Licence du dépôt DILA](https://www.data.gouv.fr/datasets/comptes-associations)

Le contrôle sur une base Neo4j jetable a utilisé les sept notices officielles, soit 23 fonctions. Après l’import Entreprise, une des fonctions privées était rattachée à une unité légale. Une seconde collecte a conservé la même version. La fiche de la fondation et sa carrière ont également été vérifiées après introduction d’un organisme homonyme, changement de photographie, restriction de diffusion simulée et retrait de la fonction.

Sur la copie intégrée, RabbitMQ a projeté la collection ministérielle. Le worker précédent a traité la première livraison Entreprise avec sa règle antérieure et l’a déclarée sans attestation. La commande de reconstruction de la version mise à jour a rendu le rattachement visible. La lecture inverse, les exports CSV et JSON et les quatre références ont été vérifiés. Cette attestation de présidence n’a ajouté aucune relation de commande publique ni de lobbying à la fiche.

Le lot réel suivant a interrogé 96 noms d’organisations. Dix-sept recherches ont renvoyé un résultat vide et 79 ont fourni des SIREN candidats. Les liens établis à cette étape restent internes à la revue.

Le rapprochement documentaire utilise la notice ministérielle, sa preuve active du SIREN et la date de clôture vérifiée par le dépôt DILA. Pour rattacher une mention HATVP de présidence de fondation, il exige le nom porté par la notice active, la même fonction, une désignation explicitement attestée et une date strictement comprise dans les deux périodes. Il publie le lien de la fonction à l’unité légale après validation et projection du registre. Chaque source conserve ses propres bornes. La fiche de l’organisation affiche le SIREN lorsque les preuves concordent sur une seule unité légale. L’historique de carrière présente le rattachement à l’échelle de chaque fonction. Le retrait d’un dépôt DILA s’applique à ses révisions et masque le rattachement quand cette pièce est nécessaire. [Notice ministérielle](https://www.ecologie.gouv.fr/monique-barbut) · [Déclarations publiques HATVP](https://www.hatvp.fr/fiche-nominative/?declarant=barbut-monique-29743) · [Dépôt DILA des comptes clos le 30 juin 2022](https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records/8d8e3028294429936384ce2891a4b2d5c8c2471c)

Le 7 décembre 2026, une instance isolée a projeté 6 180 déclarations HATVP et sept notices ministérielles. La synchronisation a interrogé le registre par SIREN, puis RabbitMQ a livré l’événement qui a rattaché les deux déclarations de présidence à l’unité légale `302518667`. Les fiches d’organisation et leurs parcours ont restitué cinq pièces localisées et les dates déclarées de septembre 2021 à septembre 2023. Trois autres organisations déclarées sous le même libellé sont restées sans SIREN. Un retrait simulé du dépôt DILA a masqué les deux rattachements en laissant les fonctions visibles. La restauration de la pièce a rétabli les rattachements. Le lot séparé de douze recherches par nom a terminé en 37 secondes depuis sa mise en file, avec neuf résultats ambigus et trois recherches sans résultat.

Le rapport `quality coverage` a compté trois fiches résolues pour cette unité légale. Pour les noms encore associés à des mentions actives, il a relevé 23 621 recherches en attente, une à reprendre après changement de source, neuf résultats ambigus et trois sans résultat. Au plafond de deux lots de 96 recherches par jour, le premier passage sur les noms en attente représenterait au moins 124 exécutions quotidiennes réussies.

La qualification a simulé la correction d’un nom et d’un libellé, le retrait d’une ancienne révision du dépôt et deux unités légales attestées pour des fonctions distinctes sur la même fiche. Les deux preuves de fonction sont restées visibles dans ce dernier cas et la fiche a masqué l’identité juridique globale. Un retrait entre acceptation et projection a produit un ensemble projeté plus petit que l’ensemble accepté. Au retour de la preuve, le contrôle du même jour a émis et projeté un nouvel événement.

Depuis l’une des fiches de WWF France, la liste des fonctions suit le registre courant et vérifie les preuves de chaque fiche rattachée. Elle présente la présidence de la notice et les deux présidences déclarées, chacune avec ses dates et sa référence d’origine. Un rattachement HATVP ouvre uniquement les fonctions corroborées. Un SIRET, des unités légales incompatibles ou le retrait d’une preuve écartent la navigation vers la fiche concernée. Le filtre d’organisation de la recherche et des exports de carrière applique la même règle.

Les fiches rattachées à une unité légale par des preuves documentaires utilisent le SIREN confirmé pour ouvrir sa fiche au répertoire des représentants d’intérêts et lire ses marchés publics. Un établissement identifié par un SIRET conserve son périmètre dans la lecture des marchés. Le répertoire et les éditions DECP doivent être publics et actifs.

La notice WWF France exposait déjà son SIREN et quatre preuves. Après projection du répertoire HATVP, le lien était absent avant la correction. La fiche ouvre désormais la déclaration du même SIREN et les 25 premières activités fournissent chacune un localisateur. Pour Groupama Asset Management, les deux avis BODACC ont permis de retrouver quatre versions de marchés de l’édition DECP de janvier 2025 avec le rôle de titulaire et leur localisateur. La réponse initiale était vide. Les essais ont masqué le lien après retrait d’une preuve, quand l’identité du registre était en diffusion interne et quand deux SIREN étaient documentés avec une seule projection juridique. [Répertoire HATVP](https://www.hatvp.fr/open-data-repertoire/) · [Édition DECP de janvier 2025](https://www.data.gouv.fr/api/1/datasets/r/07478a30-2741-4d89-85bc-f47d72ad49bc)

Le relevé `quality coverage` indique combien de fiches HATVP disposent d’un SIREN documentaire unique et combien de fonctions disposent individuellement d’une preuve documentaire et d’une inscription en cours de diffusion. Les présidences déclarées gardent leur secteur inconnu et restent hors du décompte des employeurs privés attestés.

L’API expose `legalIdentity.organizationSector` avec le code de forme juridique et la référence du registre courant. Les catégories Sirene 9220, 9230 et 9260 qualifient le secteur associatif. La catégorie 3205 qualifie les organisations internationales. Les catégories 5415, 5515 et 5615 qualifient les sociétés d’économie mixte. Les fondations conservent le code 9300 avec un secteur indéterminé. Un rattachement juridique biographique exige une notice active dans une source publique. La mesure `documentaryEmployersWithOrganizationSector` compte les employeurs HATVP disposant d’un rattachement documentaire unique et d’une catégorie qualifiante. Le secteur de la fonction et le régime du contrat requièrent leurs propres preuves. [Nomenclature des catégories juridiques de l’Insee](https://www.insee.fr/fr/information/2028129)

Sur une copie Neo4j de 6 180 déclarations actives, deux des cinq fiches d’intérêts portant le libellé « WWF France » ont restitué le code 9300 et cinq preuves localisées, avec un secteur indéterminé. Les trois autres fiches n’avaient pas de rattachement documentaire. Un contrôle distinct a relié trois fiches du répertoire des représentants d’intérêts aux réponses courantes du registre par leur SIREN publié. Amnesty International France est qualifiée d’association (9220). Les deux autres restent indéterminées, dont une société dont le nom contient « économie mixte » mais dont la catégorie est 5599. [Réponse du registre pour Amnesty International France](https://recherche-entreprises.api.gouv.fr/search?q=308238401) · [Réponse du registre pour la société d’économie mixte d’actions pour la revalorisation des déchets et des énergies locales](https://recherche-entreprises.api.gouv.fr/search?q=331984641)

Sur la copie Neo4j de 52 741 fonctions, le relevé a compté deux fiches HATVP et deux fonctions ainsi résolues, pour trois fiches juridiquement résolues en incluant la notice. Depuis la fiche ministérielle, `PROFILE` a rendu trois lignes en 1,77 s, avec 4 187 accès logiques à la base. Les appels à la carrière depuis les trois fiches ont pris de 230 à 299 ms avec le plan en cache. La première lecture a pris 24,7 s sur l’hôte de qualification. Le retrait du dépôt, la restriction de diffusion et l’ajout d’un SIRET sur une déclaration ont masqué les rattachements concernés. Une fonction ajoutée à une fiche HATVP est restée visible sur sa seule fiche en l’absence de preuve.

La recherche combine les critères de source, de secteur, d’organisme, de type de rôle, de preuve et d’années sur une même fonction. Une transition exige que la dernière date possible de fin précède la première date possible de début. Les dates absentes restent inconnues. Le parcours Jean-Marie Rausch a été vérifié avec une preuve institutionnelle de l’activité privée et le référentiel officiel du Sénat. Les exports CSV et JSON reprennent les critères et les preuves de la recherche. Le retrait d’une version ou d’une modification DECP retire aussi de ces exports les localisateurs des occurrences masquées.

## Notices du ministère de la Transition écologique

L’ordonnanceur lit l’index des ministres et découvre les notices qu’il référence. Une nouvelle fonction ministérielle attestée dans l’annuaire DILA pour le site de ce ministère demande une vérification anticipée. Le job est indépendant de l’import de l’annuaire, s’exécute au plus tôt selon le bail et le délai de reprise existants, et cède la priorité lorsque les projections prennent du retard. Sur une copie isolée, un import DILA officiel a déclenché la collecte avant son échéance et les sept notices ont été projetées via RabbitMQ. [Index officiel](https://www.ecologie.gouv.fr/ministres)

La collecte a publié sept notices et 23 fonctions étayées. Le parseur lit les périodes effectivement écrites et rattache chaque fonction à un organisme explicitement cité. La notice de Catherine Chabaud documente une activité de diffusion sur Europe 1 entre 2002 et 2005, puis de réalisation pour France Télévisions entre 2006 et 2007. Ces preuves laissent le statut contractuel et le secteur d’exercice indéterminés. La collecte se limite aux passages professionnels et à leurs localisateurs. [Notice ministérielle](https://www.ecologie.gouv.fr/catherine-chabaud) · [Conditions de réutilisation](https://www.ecologie.gouv.fr/mentions-legales)

Le manifeste `backend/Data/biographies-associations.json` indique la notice, la désignation attestée, la fonction et les deux références. Le même code contrôle chaque entrée. Il exige une seule fonction concordante et un dépôt dont le SIREN, la dénomination et la date de clôture correspondent. L’acte historique reste une référence vérifiée lors de la constitution du manifeste. [Jeu de données DILA](https://journal-officiel-datadila.opendatasoft.com/explore/dataset/jo_associations/information/)

L’import des sources officielles a projeté sept notices ministérielles et 23 fonctions via RabbitMQ. La fiche de la fondation a présenté le dépôt, l’acte, la notice et le registre. Le retrait par l’identifiant historique du dépôt a masqué le SIREN. Une version documentaire simulée du même dépôt et le rejeu de la collection ont conservé le masquage.

Les fonctions répétées au même organisme sont distinguées par la précision minimale de leurs périodes. Un raffinement des dates conserve l’identifiant tant que les bornes qui distinguent les fonctions concordent. Les retraits du rôle d’origine couvrent les identifiants qui en dérivent. Une réécriture des bornes au niveau qui distingue deux mandats peut demander une rectification explicite.

Le site info.gouv.fr renvoie un challenge Cloudflare aux requêtes depuis ce runtime. Les notices nominatives de la Cour des comptes ont été écartées à cause de la clause d’accord préalable. L’échantillon Sénat et le champ professionnel d’AMO20 renseignent une profession sans documenter à eux seuls un employeur pendant une période. Ces limites s’appliquent à l’extension de la découverte, qui reste ciblée sur un fournisseur vérifié. [Mentions légales de la Cour des comptes](https://www.ccomptes.fr/fr/mentions-legales)

## Nominations gouvernementales et déclarations HATVP

Sur la même archive officielle du 8 novembre 2026 et la fenêtre 1990–2026, la version 5 extrait 10 347 mesures, contre 10 100 en version 4. Les 247 nominations gouvernementales ajoutées conservent le segment nominatif et l’en-tête de l’article avec leurs localisateurs. La projection de l’archive contient 10 346 décisions distinctes. Les listes qui nécessitent un sous-en-tête d’autorité restent hors de ce périmètre. [Décret du 12 octobre 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052382035) · [Décret du 23 décembre 2024](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050822328)

Le lien exige que l’annuaire DILA cite le décret et que le nom et le portefeuille concordent dans les trois sources. La déclaration HATVP doit aussi identifier le ministère et donner le début du mandat au jour près. Le jour d’effet explicite du décret est utilisé en priorité. Quand l’acte est silencieux sur l’effet, le jour de signature peut corroborer le mandat. Un écart entre éditions actives d’un même article, plusieurs affectations possibles ou une autre identité canonique établie empêchent de publier le rapprochement.

Après projection de l’archive, l’échéance d’identité a accepté neuf liens sur sept fiches canoniques reliant DILA, HATVP et JORF. La fiche de Laurent Panifous relie quatre identités sources, dont deux déclarations HATVP. Elle affiche une seule nomination, signée le 12 octobre 2025 et publiée le 13 octobre, avec une date d’effet inconnue. Une déclaration de Roland Lescure indiquant le 5 octobre a été écartée pour ce décret. Celle indiquant le 12 octobre est reliée. [Affectation DILA de Laurent Panifous](https://lannuaire.service-public.gouv.fr/gouvernement/f43cbfee-3a8b-409f-9e31-ff0222b2a994) · [Article 2 de nomination](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052382038)

La chronologie regroupe l’affectation DILA et les déclarations concordantes sur une ligne. Elle conserve les dates HATVP dans les pièces déclaratives. Le relevé suivant la projection compte 214 canoniques multisources, 80 parcours avec des fonctions de plusieurs sources et 7 affectations DILA dans ces parcours. Il inclut l’archive version 5 et une archive quotidienne.

Le parcours a été consulté depuis la fiche canonique et chacune de ses fiches sources. La révocation, le rejeu des deux anciens événements et la reconstruction ont laissé la fiche masquée. La restauration a rétabli ses deux liens. Dans la copie locale, une édition contradictoire du même article a masqué l’association pendant le contrôle. Le retrait simulé d’un ancien identifiant de mandat HATVP a écarté la déclaration concernée en conservant l’autre preuve.

### Activités répétées dans des déclarations concordantes

Sur la fiche canonique et dans son parcours, une activité professionnelle, de conseil ou de direction peut occuper une seule ligne lorsque des preuves actives rattachent déjà ses déclarants à la même personne. Le libellé de la fonction, l’organisme déclaré, le type, le statut, le secteur et les deux dates avec leurs précisions doivent coïncider. Chaque déclaration doit avoir une seule preuve correspondante dans le graphe. Une période incomplète, une contradiction ou des identifiants juridiques divergents laissent les lignes séparées. La ligne commune conserve les références et les localisateurs de chaque déclaration. Chaque fiche source conserve ses propres activités.

La copie intégrée a confirmé neuf activités répétées dans deux parcours dont le rapprochement est déjà attesté. La fiche et la route de parcours restituent chacune une ligne par activité avec deux références distinctes. Le retrait temporaire d’une activité source a conservé la ligne et la preuve de l’autre déclaration. Sur Neo4j isolé, un début en mars 2025 et une fin en décembre 2024 restent sur deux lignes. Un début au 15 mars 2025 et une fin au mois de mars 2025 restent compatibles. L’index CSV de la HATVP identifie le dossier du déclarant. Il ne contient pas l’UUID du XML global. La vérification d’un nouveau dossier exige le XML individuel correspondant. [Notice des données ouvertes HATVP](https://www.hatvp.fr/wordpress/wp-content/uploads/2017/07/notice-open-data.pdf)

## Notices de l’espace presse de Bercy

Le manifeste vérifié ajoute deux notices et sept fonctions, en complément des sept notices découvertes auprès de la Transition écologique. À chaque collecte, le connecteur vérifie le titre nominatif et les passages professionnels dans la page HTML officielle. Il contrôle les dates portées par les métadonnées `article:published_time` et `article:modified_time`. Le pied de page publie la licence ouverte Etalab 2.0 et les mentions légales identifient le service de la communication du ministère comme responsable éditorial. [Mentions légales](https://presse.economie.gouv.fr/mentions-legales/)

La notice de Roland Lescure, publiée le 31 août 2023 et mise à jour le 22 septembre 2026, documente deux fonctions de direction chez Natixis Asset Management et Groupama Asset Management ainsi que deux responsabilités à l’Assemblée nationale. Les périodes reprennent leur précision d’origine. La notice de Clara Chappaz, publiée le 24 décembre 2024 et mise à jour le 18 février 2025, documente la direction commerciale de Vestiaire Collective, la direction de la mission French Tech et le secrétariat d’État chargé de l’intelligence artificielle et du numérique. La période chez Vestiaire Collective reste inconnue. [Notice Roland Lescure](https://presse.economie.gouv.fr/roland-lescure-114396/) · [Notice Clara Chappaz](https://presse.economie.gouv.fr/clara-chappaz-140607/)

Le BODACC permet de rattacher la fonction de direction exercée de 2006 à 2009 à l’unité légale Groupama Asset Management (SIREN `389522152`). L’avis du 25 juin 2008 donne la dénomination et le numéro d’immatriculation. Dans l’avis du 27 juin, la rubrique d’administration de la SICAV SECURI-GAN indique que Roland Lescure représentait Groupama Asset Management. La collecte compare en mémoire tous les champs structurés du siège social dans les deux avis. Elle conserve les métadonnées, les localisateurs et les empreintes des faits vérifiés. Une correction concordante du siège modifie ces empreintes. Le titre et la période viennent de la notice de Bercy, tandis que le statut contractuel reste indéterminé. [Immatriculation de Groupama Asset Management](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801102803) · [Administration de SECURI-GAN](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801121165) · [Licence ouverte du BODACC](https://www.data.gouv.fr/datasets/bodacc)

Lors de la qualification isolée, le poste déjà importé a gardé son identifiant et sa période 2006–2009. L’événement de résolution de l’unité légale a été publié dans RabbitMQ puis projeté dans Neo4j. La fiche de la personne, la navigation depuis l’organisation et les exports CSV et JSON ont restitué le SIREN et la recherche des transitions du privé vers le public a retrouvé le parcours. La fiche et l’export JSON ont affiché quatre références documentaires, dont les deux avis BODACC avec leurs localisateurs.

La collecte interroge uniquement ces deux identifiants d’avis. Une réponse manquante ou contradictoire retire l’attestation de la prochaine photographie et conserve la fonction biographique. La publication du SIREN dépend de la projection Entreprise et de l’autorisation de diffusion courante. Le même retrait de preuve s’applique que pour WWF France. L’identité juridique des autres employeurs privés de ces deux notices reste à corroborer. L’accès direct aux pages sélectionnées a été vérifié avec le client de collecte. L’API WordPress renvoie HTTP 401 et la couverture du plan de site reste à qualifier. Les deux notices sont sélectionnées dans le manifeste.

L’import et la projection RabbitMQ du manifeste ont restitué quatre notices et onze fonctions sur la copie intégrée. La recherche d’une transition du privé vers le public retrouve Roland Lescure avec des bornes datées. La fonction de Clara Chappaz chez Vestiaire Collective demeure visible avec ses dates inconnues. Son parcours est écarté de ce filtre chronologique.

## Notice du ministère de l’Agriculture

La notice de Serge Papin ajoute deux fonctions documentées par le ministère de l’Agriculture. Le paragraphe nominatif de la section « Les parcours des co-présidents » documente la présidence-direction générale de Système U depuis 2005. Le chapeau atteste la coprésidence d’un atelier des États généraux de l’alimentation en 2017, au titre de cette consultation gouvernementale. Les bornes de la coprésidence restent inconnues. L’import conserve les faits et une référence attribuée qui indique où les vérifier. [Article du ministère de l’Agriculture (agriculture.gouv.fr)](https://agriculture.gouv.fr/egalim-rendre-les-prix-dachat-des-produits-agricoles-plus-remunerateurs-pour-les-agriculteurs) · [Mentions légales du ministère de l’Agriculture (agriculture.gouv.fr)](https://agriculture.gouv.fr/mentions-legales)

Deux avis BODACC du 2 août 2017 documentent le même mandat de président du conseil d’administration et directeur général sous les dénominations Système U Centrale Nationale puis Coopérative U Enseigne, pour le SIREN `304602956`. Le communiqué ministériel de 2020 emploie le terme « ancien ». L’avis de 2018 identifie le successeur et sa date de modification au registre. La date de départ de Serge Papin reste inconnue dans le parcours importé. La fonction demeure documentée si les avis de 2017 ne permettent plus de vérifier le SIREN. [Avis Système U Centrale Nationale](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461424) · [Avis de changement de dénomination](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461446) · [Avis de modification des représentants](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201801355221) · [Communiqué du ministère de l’Agriculture](https://agriculture.gouv.fr/julien-denormandie-et-agnes-pannier-runacher-ont-reuni-le-comite-de-suivi-des-relations-0)

Le connecteur a vérifié la notice et les deux avis sur les sources officielles. Un rôle modifié ou un SIREN discordant dans le BODACC écarte le rattachement juridique. Un paragraphe nominatif déplacé en dehors de la section biographique est rejeté.

Sur la copie de qualification, les deux fonctions ont été projetées après import des sources officielles et livraison par RabbitMQ. L’import du registre courant a rendu le SIREN 304602956 visible depuis l’organisation, dans la recherche des parcours mixtes et dans les exports CSV et JSON. Les deux avis et la référence ministérielle restent consultables. La référence à l’article ministériel est un lien attribué, sans reprise textuelle. Le retrait temporaire de chaque avis sur la copie a masqué le SIREN dans la navigation inverse et l’export tout en conservant la fonction. La date de départ reste inconnue, ce qui exclut cette fonction de la recherche des transitions strictement datées.

## Marchés publics et mesures de prévention

Les trois éditions DECP de janvier à mars 2024 ont été importées et projetées avec la CLI existante. Elles couvrent 8 719 marchés distincts et 9 294 versions dotées d’un localisateur. Le mois désigne l’édition du catalogue, qui peut contenir des notifications plus anciennes ou des dates incohérentes. [Catalogue officiel DECP](https://www.data.gouv.fr/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides)

La commande `import decp 2022` cible le fichier annuel à partir de son titre dans le catalogue. Le connecteur résout son identifiant de ressource et vérifie la redirection, la taille et la somme de contrôle du catalogue avant de lire les marchés. Lors d’un nouvel import annuel, le fichier est réutilisé si l’identifiant de ressource et la somme de contrôle du catalogue concordent avec ceux de l’édition acceptée. Une somme absente ou différente déclenche le téléchargement et la validation habituels. Le suivi automatique continue de rafraîchir les éditions mensuelles. Au 6 décembre 2026, 2022 est le seul fichier annuel JSON officiel sous la limite d’import de 256 Mio. [Ressource annuelle 2022](https://www.data.gouv.fr/api/1/datasets/r/59ba0edb-cf94-4bf1-a546-61f561553917)

Sur le fichier 2022 de 20 595 096 octets, le connecteur a lu 8 756 entrées et conservé 7 959 marchés, 8 732 versions et 1 681 modifications. Les 24 entrées écartées sont des concessions sans identifiant acheteur exploitable. La lecture conserve les localisateurs exacts des titulaires et des modifications, ainsi que les montants et les durées historiques. Les titulaires comprennent 31 occurrences de type TVA, HORS-UE ou RIDET sur 30 marchés. Leur identifiant déclaré et leur preuve sont conservés sans rattachement à une unité légale française. Le millésime désigne le fichier publié. Parmi les entrées retenues, 351 notifications portent sur 2022 et 6 843 sur 2024.

RabbitMQ a livré un seul événement DECP annuel et Neo4j l’a projeté aux côtés des trois éditions mensuelles. Le second appel CLI a terminé en état `unchanged`, avec le même document et sans nouvel événement. Un contrôle du connecteur a observé un seul appel au catalogue sur ce chemin. L’API des marchés a restitué le type TVA et le localisateur précis de l’attributaire déclaré.

La comparaison avec janvier à mars 2024 ne relève aucune clé de marché commune. La comparaison avec les fichiers de juillet et août 2024 relève 3 274 clés communes et 3 298 couples clé/contenu concordants sur les champs comparés (objet, métadonnées, dates, montant, durée, titulaires SIREN/SIRET et modifications). Aucune empreinte brute d’objet JSON n’est commune aux deux ensembles. La clé formée du SIRET acheteur et de l’identifiant publié réunit ces occurrences sous le même marché. L’empreinte des octets de chaque objet conserve ses versions et leurs preuves, y compris lorsque deux sérialisations portent les mêmes champs comparés.

Le registre de prévention a projeté 108 références. Six décrets disposent aussi de l’article original du JORF. Les preuves indiquent le périmètre, l’autorité désignée et les dates attestées par le XML. Trois articles supplémentaires ont été vérifiés à partir des octets de l’archive DILA, dont le décret 2025-1104 qui désigne la ministre chargée de la transition écologique. L’API présente une seule mesure par référence et permet de consulter à la fois le registre et l’article. [Décret 2025-475](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000051672405) · [Décret 2025-543](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000051745501) · [Décret 2025-1104](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052820350)

Le catalogue HATVP a livré 834 références d’avis. La HATVP distingue les déclarations diffusées en données ouvertes des autres contenus du site. Ses mentions légales excluent les usages commerciaux et fixent les conditions de reproduction de ces autres contenus. Le texte des avis détaillés reste hors extraction dans ce périmètre. Les avis de mobilité renseignent des projets et les déports décrivent un transfert d’attributions. [Catalogue des avis](https://www.hatvp.fr/consulter-les-deliberations-et-avis/) · [Conditions HATVP](https://www.hatvp.fr/mentions-legales/) · [Périmètre des déclarations en données ouvertes](https://www.hatvp.fr/open-data)

## Comparatif de qualification du 6 décembre 2026

La colonne initiale reprend le relevé décrit en tête de ce document. La copie intégrée a été mesurée à 22 h 57 UTC après la projection des déclarations, notices, scrutins, marchés, preuves juridiques et mesures JORF version 7. Les éditions et fenêtres historiques diffèrent selon les sources entre les deux relevés. La dernière ligne compare le même stock JORF.

| Indicateur | Relevé initial | Copie de qualification |
|---|---:|---:|
| Identités sources | 20 745 | 58 414 |
| Personnes canoniques | 0 | 214 |
| Personnes canoniques liées à plusieurs sources | 0 | 214 |
| Parcours sources documentés | 19 834 | 19 530 |
| Parcours sources avec plusieurs fonctions | 8 275 | 7 522 |
| Parcours canoniques avec des fonctions de plusieurs sources | 0 | 80 |
| Parcours sources publics et privés | 2 | 6 |
| Parcours canoniques publics et privés | 0 | 1 |
| Transitions strictes au sein d’une fiche source | 0 | 1 du public vers le privé et 1 du privé vers le public |
| Organismes privés de parcours dont l’unité légale est résolue | 0 sur 2 | 3 sur 7 |
| Fiches sources d’organisation avec unité légale résolue, tous secteurs | 1 | 485 |
| Groupes de mentions au même nom | 2 946 | 10 004 |
| Identités sous une notice biographique | 2 | 12 |
| Positions de vote de l’Assemblée sans acteur | 90 001 sur 1 519 969 | 0 sur 1 519 969 |
| Positions de vote du Sénat sans acteur, parmi celles rattachées à un scrutin | 0 | 0 sur 1 730 088 |
| Positions sans localisateur dans le périmètre mesuré | 0 | 0 |
| Positions et décisions stockées sans document | 0 | 0 |
| Contradictions de dates | 4 | 4 |
| Mesures extraites sur le même stock JORF historique 1990–2026 | 6 848 | 38 880 |

Les 485 fiches d’organisation incluent des rattachements vérifiés à partir de la commande publique. Plusieurs fiches peuvent partager un SIREN. Les trois unités privées attestées dans les parcours sont WWF France, Groupama Asset Management et Coopérative U. La mesure identifie 49 772 organismes HATVP associés à des positions de secteur indéterminé. Leur dénomination reste consultable avec la déclaration. Le nombre d’organismes privés connus porte sur les rôles dont le secteur est documenté. Les sept ministres reliés aux trois sources contribuent aux 80 parcours comportant des fonctions de plusieurs sources. La copie avait 38 884 mesures JORF visibles en comptant l’archive quotidienne en plus du stock.

Le relevé des groupes au même nom conserve la règle initiale pour la comparaison. L’audit interne recense aussi 9 994 groupes non résolus selon une normalisation qui tient compte de la casse, des accents, des séparateurs et de l’ordre des mots. Dans la photographie HATVP active, les 6 180 identifiants de déclaration portent le même format `20171221`, chacun présent une seule fois. La lecture a conservé 8 095 activités professionnelles, 43 613 fonctions dirigeantes, 752 activités de conseil et 258 mandats publics, tous localisés. Les déclarations patrimoniales détaillées et les informations relatives aux proches restent exclues.

Les 9 732 positions du Sénat sans identifiant de scrutin exploitable restent comptées à part. Sur la copie, le contrôle qualité compte quatre contradictions de dates à 22 h 57 UTC. Il relève zéro événement confirmé sans projection, zéro identité active sans preuve courante, zéro fait toujours présent après purge et zéro unité avec identités juridiques contradictoires. Un test de reprise a remis en file un message confirmé dont le reçu de projection manquait. Les traces d’import contiennent des opérations de découverte et d’extraction avec des compteurs agrégés. Les URL nominatives ont été retirées des attributs de requête échantillonnés.

La qualification intégrée a observé les opérations de téléchargement, lecture, écriture, réconciliation et validation des imports DECP ainsi que le contrôle du graphe dans la sortie OpenTelemetry. Le second import annuel a consulté le catalogue sans redemander les 20 595 096 octets du fichier.

Les recherches et rapprochements utilisent des données officielles sans appel à un modèle. Le stock JORF qualifié représente 1 754 209 938 octets compressés. Les contrôles des unités légales et des notices ont utilisé les interfaces publiques amont et les délais de reprise existants. Les contrôles portent sur les échantillons décrits. Les sauvegardes et copies existantes restent soumises à leurs durées de conservation et au cadre juridique applicable avant toute diffusion publique.

La recherche BODACC par dénomination a aussi été testée sur DES LIS CHOCOLAT. Deux annonces situées dans la période de présidence déclarée ne nomment pas le président. Deux annonces hors période corroborent la personne et la fonction. Le cas reste interne à la vérification des candidats. [Déclaration d’intérêts](https://www.hatvp.fr/livraison/dossiers/jullemier-denis-di24872-departement-77.pdf#page=2) · [Avis BODACC 2024](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202400503791)

### Pull requests

- [Relevé initial et métriques](https://github.com/armeldemarsac92/demotrack/pull/18)
- [Rapprochements DILA et Journal officiel](https://github.com/armeldemarsac92/demotrack/pull/19)
- [Rapprochements HATVP et Parlement](https://github.com/armeldemarsac92/demotrack/pull/20)
- [Référentiel des scrutins historiques](https://github.com/armeldemarsac92/demotrack/pull/21)
- [Nominations collectives du Journal officiel](https://github.com/armeldemarsac92/demotrack/pull/22)
- [Fonctions, recherches et exports](https://github.com/armeldemarsac92/demotrack/pull/23)
- [Notices ministérielles, déports et bilan](https://github.com/armeldemarsac92/demotrack/pull/24)
- [Nominations ministérielles et déclarations HATVP](https://github.com/armeldemarsac92/demotrack/pull/25)
- [Attestation de l’unité légale WWF France](https://github.com/armeldemarsac92/demotrack/pull/26)
- [Édition annuelle de la commande publique](https://github.com/armeldemarsac92/demotrack/pull/27)
- [Deux parcours issus des notices de Bercy](https://github.com/armeldemarsac92/demotrack/pull/28)
- [Attestation de l’unité légale Groupama Asset Management](https://github.com/armeldemarsac92/demotrack/pull/29)
- [Délégations de signature et maintiens en détachement](https://github.com/armeldemarsac92/demotrack/pull/30)
- [Parcours de Serge Papin et identité juridique de Système U](https://github.com/armeldemarsac92/demotrack/pull/31)
- [Activités répétées dans des parcours HATVP confirmés](https://github.com/armeldemarsac92/demotrack/pull/32)
