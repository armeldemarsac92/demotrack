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

La revue indépendante a identifié une date d’effet suivie d’une mention « en qualité de » que la version 6 laissait vide. La version 7 restitue le 6 janvier 2025 comme prise d’effet du maintien de Joachim Bendavid. L’arrêté a été signé le 4 avril et publié le 6 avril 2025. Le nouvel import complet du même fichier a conservé les 38 879 identifiants projetés. La comparaison entre les deux éditions retrouve une date d’effet complétée et aucune date précédemment renseignée modifiée. [Arrêté de maintien du 4 avril 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000051430637)

La revue du PR a relevé le cas d’une date placée immédiatement après « en détachement ». Le test ciblé restitue cette date et celle précédant « en qualité de ». Il laisse les dates invalides et les clauses comportant deux dates sans valeur d’effet. Le stock qualifié ne comporte pas de maintien ou de délégation individuelle avec cette date placée immédiatement après l’opération.

## Scrutins historiques de l’Assemblée nationale

Le référentiel AMO20 inclut les députés sortis de la législature courante et les mandats parlementaires qui leur sont rattachés. Le fichier contient les identifiants correspondant aux 90 001 positions initialement sans acteur. Sur la copie de qualification, la projection finale relie les 1 519 969 positions des 10 362 scrutins à un acteur exact, avec zéro position sans acteur ou sans scrutin. Le référentiel projeté comprend 657 acteurs et 19 396 mandats. [Export officiel de l’Assemblée nationale](https://data.assemblee-nationale.fr/acteurs/deputes-en-exercice)

Pour le scrutin VTANR5L17V2657, la route de consultation restitue un vote « pour » avec le mandat PM842426 et le localisateur d’origine. Les positions pour lesquelles un futur export ne donne pas d’acteur correspondant sont conservées à l’intérieur de la projection pour ce jeu de données. Le flux de consultation présente les positions dont l’attribution est attestée.

## Employeurs, recherche et exports

Une fiche d’organisation donne accès aux fonctions attestées par ses sources. Quand le même SIREN est attesté pour deux fiches d’unité légale et que le registre courant autorise la diffusion, la recherche inclut les fonctions attribuées aux deux identités sources. Les résultats conservent la fiche d’origine, les preuves d’attribution et la référence juridique.

Le worker recherche les noms éligibles une seule fois par lot et rattache les nouveaux relevés aux résultats précédents. Les réponses sans résultat sont reprises après un délai de trente jours, au plus trois fois. Une réponse de l’API par nom fournit des candidats internes. Sur la base de qualification, vingt SIREN déjà attestés ont été vérifiés auprès du fournisseur et vingt-deux organisations sont juridiquement résolues dans le relevé. Les employeurs privés identifiés restent sans SIREN suffisamment corroboré. [API Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises)

Le lot réel suivant a interrogé 96 noms d’organisations. Dix-sept recherches ont renvoyé un résultat vide et 79 ont fourni des SIREN candidats. Les liens établis à cette étape restent internes à la revue.

La recherche combine les critères de source, de secteur, d’organisme, de type de rôle, de preuve et d’années sur une même fonction. Une transition exige que la dernière date possible de fin précède la première date possible de début. Les dates absentes restent inconnues. Le parcours Jean-Marie Rausch a été vérifié avec une preuve institutionnelle de l’activité privée et le référentiel officiel du Sénat. Les exports CSV et JSON reprennent les critères et les preuves de la recherche. Le retrait d’une version ou d’une modification DECP retire aussi de ces exports les localisateurs des occurrences masquées.

## Notices du ministère de la Transition écologique

L’ordonnanceur lit l’index des ministres et découvre les notices qu’il référence. Une nouvelle fonction ministérielle attestée dans l’annuaire DILA pour le site de ce ministère demande une vérification anticipée. Le job est indépendant de l’import de l’annuaire, s’exécute au plus tôt selon le bail et le délai de reprise existants, et cède la priorité lorsque les projections prennent du retard. Sur une copie isolée, un import DILA officiel a déclenché la collecte avant son échéance et les sept notices ont été projetées via RabbitMQ. [Index officiel](https://www.ecologie.gouv.fr/ministres)

La collecte a publié sept notices et 23 fonctions étayées. Le parseur lit les périodes effectivement écrites et rattache chaque fonction à un organisme explicitement cité. La notice de Catherine Chabaud documente une activité de diffusion sur Europe 1 entre 2002 et 2005, puis de réalisation pour France Télévisions entre 2006 et 2007. Ces preuves laissent le statut contractuel et le secteur d’exercice indéterminés. La collecte se limite aux passages professionnels et à leurs localisateurs. [Notice ministérielle](https://www.ecologie.gouv.fr/catherine-chabaud) · [Conditions de réutilisation](https://www.ecologie.gouv.fr/mentions-legales)

Les fonctions répétées au même organisme sont distinguées par la précision minimale de leurs périodes. Un raffinement des dates conserve l’identifiant tant que les bornes qui distinguent les fonctions concordent. Les retraits du rôle d’origine couvrent les identifiants qui en dérivent. Une réécriture des bornes au niveau qui distingue deux mandats peut demander une rectification explicite.

Le site info.gouv.fr renvoie un challenge Cloudflare aux requêtes depuis ce runtime. Les notices nominatives de la Cour des comptes ont été écartées à cause de la clause d’accord préalable. L’échantillon Sénat et le champ professionnel d’AMO20 renseignent une profession sans documenter à eux seuls un employeur pendant une période. Ces limites s’appliquent à l’extension de la découverte, qui reste ciblée sur un fournisseur vérifié. [Mentions légales de la Cour des comptes](https://www.ccomptes.fr/fr/mentions-legales)

## Nominations gouvernementales et déclarations HATVP

Sur la même archive officielle du 8 novembre 2026 et la fenêtre 1990–2026, la version 5 extrait 10 347 mesures, contre 10 100 en version 4. Les 247 nominations gouvernementales ajoutées conservent le segment nominatif et l’en-tête de l’article avec leurs localisateurs. La projection de l’archive contient 10 346 décisions distinctes. Les listes qui nécessitent un sous-en-tête d’autorité restent hors de ce périmètre. [Décret du 12 octobre 2025](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052382035) · [Décret du 23 décembre 2024](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050822328)

Le lien exige que l’annuaire DILA cite le décret et que le nom et le portefeuille concordent dans les trois sources. La déclaration HATVP doit aussi identifier le ministère et donner le début du mandat au jour près. Le jour d’effet explicite du décret est utilisé en priorité. Quand l’acte est silencieux sur l’effet, le jour de signature peut corroborer le mandat. Un écart entre éditions actives d’un même article, plusieurs affectations possibles ou une autre identité canonique établie empêchent de publier le rapprochement.

Après projection de l’archive, l’échéance d’identité a accepté neuf liens sur sept fiches canoniques reliant DILA, HATVP et JORF. La fiche de Laurent Panifous relie quatre identités sources, dont deux déclarations HATVP. Elle affiche une seule nomination, signée le 12 octobre 2025 et publiée le 13 octobre, avec une date d’effet inconnue. Une déclaration de Roland Lescure indiquant le 5 octobre a été écartée pour ce décret. Celle indiquant le 12 octobre est reliée. [Affectation DILA de Laurent Panifous](https://lannuaire.service-public.gouv.fr/gouvernement/f43cbfee-3a8b-409f-9e31-ff0222b2a994) · [Article 2 de nomination](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052382038)

La chronologie regroupe l’affectation DILA et les déclarations concordantes sur une ligne. Elle conserve les dates HATVP dans les pièces déclaratives. Le relevé suivant la projection compte 214 canoniques multisources, 80 parcours avec des fonctions de plusieurs sources et 7 affectations DILA dans ces parcours. Il inclut l’archive version 5 et une archive quotidienne.

Le parcours a été consulté depuis la fiche canonique et chacune de ses fiches sources. La révocation, le rejeu des deux anciens événements et la reconstruction ont laissé la fiche masquée. La restauration a rétabli ses deux liens. Dans la copie locale, une édition contradictoire du même article a masqué l’association pendant le contrôle. Le retrait simulé d’un ancien identifiant de mandat HATVP a écarté la déclaration concernée en conservant l’autre preuve.

## Marchés publics et mesures de prévention

Les trois éditions DECP de janvier à mars 2024 ont été importées et projetées avec la CLI existante. Elles couvrent 8 719 identifiants de marché distincts et 9 294 versions dotées d’un localisateur. Le mois de l’édition désigne le fichier du catalogue. Certaines notifications remontent à des années antérieures et le fichier contient aussi des dates incohérentes. Les ressources annuelles historiques, dont les schémas diffèrent, restent à qualifier. [Catalogue officiel DECP](https://www.data.gouv.fr/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides)

Le registre de prévention a projeté 108 références. Six décrets disposent aussi de l’article original du JORF. Les preuves indiquent le périmètre, l’autorité désignée et les dates attestées par le XML. Trois articles supplémentaires ont été vérifiés à partir des octets de l’archive DILA, dont le décret 2025-1104 qui désigne la ministre chargée de la transition écologique. L’API présente une seule mesure par référence et permet de consulter à la fois le registre et l’article. [Décret 2025-475](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000051672405) · [Décret 2025-543](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000051745501) · [Décret 2025-1104](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052820350)

Le catalogue HATVP a livré 834 références d’avis. Les textes détaillés restent hors extraction, avec des conditions de réutilisation à qualifier. Les avis de mobilité renseignent des projets et les déports décrivent un transfert d’attributions. [Catalogue des avis](https://www.hatvp.fr/consulter-les-deliberations-et-avis/) · [Conditions HATVP](https://www.hatvp.fr/mentions-legales/)

## Comparatif de qualification du 6 décembre 2026

La colonne initiale reprend le relevé décrit en tête de ce document. La colonne de qualification provient de la copie enrichie utilisée pour les imports réels, dont les éditions, sources présentes et fenêtres historiques diffèrent du relevé initial. Les deux colonnes décrivent la connaissance disponible dans leur périmètre. La comparaison à archive identique est renseignée séparément pour le JORF.

| Indicateur | Relevé initial | Copie de qualification |
|---|---:|---:|
| Identités sources | 20 745 | 26 379 |
| Personnes canoniques | 0 | 208 |
| Personnes canoniques liées à plusieurs sources | 0 | 208 |
| Parcours sources documentés | 19 834 | 19 527 |
| Parcours sources avec plusieurs fonctions | 8 275 | 7 519 |
| Parcours canoniques avec des fonctions de plusieurs sources | 0 | 73 |
| Parcours sources publics et privés | 2 | 3 |
| Parcours canoniques publics et privés | 0 | 1 |
| Transitions strictes au sein d’une fiche source | 0 | 1 du public vers le privé |
| Employeurs privés juridiquement résolus | 0 sur 2 | 0 sur 3 |
| Organisations juridiquement résolues, tous secteurs | 1 | 22 |
| Groupes de mentions au même nom | 2 946 | 4 291 |
| Identités sous une notice biographique | 2 | 9 |
| Positions de vote de l’Assemblée sans acteur | 90 001 sur 1 519 969 | 0 sur 1 519 969 |
| Positions de vote du Sénat sans acteur, parmi celles rattachées à un scrutin | 0 | 0 sur 1 730 088 |
| Positions sans localisateur dans le périmètre mesuré | 0 | 0 |
| Contradictions de dates | 4 | 4 |
| Mesures JORF sur le même stock historique 1990–2026 | 6 848 | 10 100 |

Ce relevé précède l’ajout des rapprochements ministériels. Ses 208 fiches canoniques se répartissent entre 130 rapprochements DILA–JORF, 77 HATVP–Parlement et un rapprochement Sénat–biographie. Les preuves DILA–JORF documentent des nominations. Le compteur de plusieurs expériences provenant de différentes sources exige des fonctions sur ces sources et reste à zéro dans ce sous-ensemble DILA.

Le relevé des groupes au même nom conserve la règle initiale pour la comparaison. L’audit interne regroupe aussi les variantes de casse, d’accents, de séparateurs et d’ordre des mots. Les règles qui publient un rapprochement continuent d’exiger leurs preuves documentaires propres. Six couples de fonctions HATVP aux mêmes libellés, organismes et mois ont aussi été examinés. La déclaration distingue une activité professionnelle et une activité de conseil, et chaque qualification conserve sa preuve.

Les 9 732 positions du Sénat sans identifiant de scrutin exploitable restent comptées à part. Sur la copie, le contrôle qualité compte quatre contradictions de dates et aucun événement confirmé sans projection à l’instant du relevé. Un test de reprise a remis en file un message confirmé dont le reçu de projection manquait. Les traces d’import contiennent des opérations de découverte et d’extraction avec des compteurs agrégés. Les URL nominatives ont été retirées des attributs de requête échantillonnés.

Les recherches et rapprochements utilisent des données officielles sans appel à un modèle. Les contrôles portent sur les échantillons décrits. Les sauvegardes et copies existantes restent soumises à leurs durées de conservation et au cadre juridique applicable avant toute diffusion publique.

### Pull requests

- [Relevé initial et métriques](https://github.com/armeldemarsac92/demotrack/pull/18)
- [Rapprochements DILA et Journal officiel](https://github.com/armeldemarsac92/demotrack/pull/19)
- [Rapprochements HATVP et Parlement](https://github.com/armeldemarsac92/demotrack/pull/20)
- [Référentiel des scrutins historiques](https://github.com/armeldemarsac92/demotrack/pull/21)
- [Nominations collectives du Journal officiel](https://github.com/armeldemarsac92/demotrack/pull/22)
- [Fonctions, recherches et exports](https://github.com/armeldemarsac92/demotrack/pull/23)
- [Notices ministérielles, déports et bilan](https://github.com/armeldemarsac92/demotrack/pull/24)
