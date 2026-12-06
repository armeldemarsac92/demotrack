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

## Scrutins historiques de l’Assemblée nationale

Le référentiel AMO20 inclut les députés sortis de la législature courante et les mandats parlementaires qui leur sont rattachés. Le fichier contient les identifiants correspondant aux 90 001 positions initialement sans acteur. Sur la copie de qualification, la projection finale relie les 1 519 969 positions des 10 362 scrutins à un acteur exact, avec zéro position sans acteur ou sans scrutin. Le référentiel projeté comprend 657 acteurs et 19 396 mandats. [Export officiel de l’Assemblée nationale](https://data.assemblee-nationale.fr/acteurs/deputes-en-exercice)

Pour le scrutin VTANR5L17V2657, la route de consultation restitue un vote « pour » avec le mandat PM842426 et le localisateur d’origine. Les positions pour lesquelles un futur export ne donne pas d’acteur correspondant sont conservées à l’intérieur de la projection pour ce jeu de données. Le flux de consultation présente les positions dont l’attribution est attestée.

## Employeurs, recherche et exports

Une fiche d’organisation donne accès aux fonctions attestées par ses sources. Quand le même SIREN est attesté pour deux fiches d’unité légale et que le registre courant autorise la diffusion, la recherche inclut les fonctions attribuées aux deux identités sources. Les résultats conservent la fiche d’origine, les preuves d’attribution et la référence juridique.

Le worker recherche les noms éligibles une seule fois par lot et rattache les nouveaux relevés aux résultats précédents. Les réponses sans résultat sont reprises après un délai de trente jours, au plus trois fois. Une réponse de l’API par nom fournit des candidats internes. Sur la première copie de qualification, vingt SIREN déjà attestés ont été vérifiés auprès du fournisseur et vingt-deux organisations ont été juridiquement résolues. Les trois organismes privés de ce relevé étaient sans SIREN suffisamment corroboré. [API Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises)

La présidence de Monique Barbut de janvier 2021 à 2023 est le premier rattachement privé qualifié ensuite. Sa notice ministérielle désigne explicitement WWF France et le Fonds mondial pour la nature France comme un même organisme. L’article 1 de la décision SOCC0710167S identifie la fondation par le SIREN 302518667 dans le cadre de l’agrément de missions de service civil volontaire. Le dépôt DILA des comptes clos le 30 juin 2022 atteste le même SIREN et la dénomination légale pendant la période de présidence. La fiche de la fondation, la liste de ses fonctions et les exports de carrière exposent leurs localisateurs distincts avec la réponse du registre. La fonction est qualifiée de présidence, avec le type « direction ». [Notice ministérielle](https://www.ecologie.gouv.fr/monique-barbut) · [Décision publiée au Journal officiel](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000275268) · [Bulletin officiel, p. 267](https://travail-emploi.gouv.fr/sites/travail-emploi/files/2024-08/TRE_20070002_0010_s000.pdf#page=267) · [Dépôt DILA](https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records/8d8e3028294429936384ce2891a4b2d5c8c2471c) · [Avis INSEE](https://api-avis-situation-sirene.insee.fr/identification/pdf/30251866700068)

La référence au Bulletin est une lecture éditoriale de l’acte publié. Chaque collecte de la notice vérifie le dépôt DILA par son identifiant et exige une réponse unique, la même unité légale et une clôture comprise dans la période de la fonction. Si le dépôt devient indisponible ou contradictoire, la prochaine photographie conserve la fonction documentée seule. Une preuve active donne la priorité au rafraîchissement par SIREN. La recherche par nom redevient éligible si cette preuve disparaît. La publication du rattachement dépend de la projection du registre et de l’autorisation de diffusion courante. Le retrait du passage biographique ou de l’une des pièces qui attestent le SIREN écarte le rattachement, y compris après reconstruction. Le retrait d’une pièce d’identification seule laisse la présidence consultable. La collecte conserve uniquement les métadonnées nécessaires du dépôt et la référence à l’acte. [Licence du dépôt DILA](https://www.data.gouv.fr/datasets/comptes-associations)

Le contrôle sur une base Neo4j jetable a utilisé les sept notices officielles, soit 23 fonctions. Après l’import Entreprise, une des fonctions privées était rattachée à une unité légale. Une seconde collecte a conservé la même version. La fiche de la fondation et sa carrière ont également été vérifiées après introduction d’un organisme homonyme, changement de photographie, restriction de diffusion simulée et retrait de la fonction.

Sur la copie intégrée, RabbitMQ a projeté la collection ministérielle. Le worker précédent a traité la première livraison Entreprise avec sa règle antérieure et l’a déclarée sans attestation. La commande de reconstruction de la version mise à jour a rendu le rattachement visible. La lecture inverse, les exports CSV et JSON et les quatre références ont été vérifiés. Cette attestation de présidence n’a ajouté aucune relation de commande publique ni de lobbying à la fiche.

Le lot réel suivant a interrogé 96 noms d’organisations. Dix-sept recherches ont renvoyé un résultat vide et 79 ont fourni des SIREN candidats. Les liens établis à cette étape restent internes à la revue.

La recherche combine les critères de source, de secteur, d’organisme, de type de rôle, de preuve et d’années sur une même fonction. Une transition exige que la dernière date possible de fin précède la première date possible de début. Les dates absentes restent inconnues. Le parcours Jean-Marie Rausch a été vérifié avec une preuve institutionnelle de l’activité privée et le référentiel officiel du Sénat. Les exports CSV et JSON reprennent les critères et les preuves de la recherche. Le retrait d’une version ou d’une modification DECP retire aussi de ces exports les localisateurs des occurrences masquées.

## Notices du ministère de la Transition écologique

L’ordonnanceur lit l’index des ministres et découvre les notices qu’il référence. Une nouvelle fonction ministérielle attestée dans l’annuaire DILA pour le site de ce ministère demande une vérification anticipée. Le job est indépendant de l’import de l’annuaire, s’exécute au plus tôt selon le bail et le délai de reprise existants, et cède la priorité lorsque les projections prennent du retard. Sur une copie isolée, un import DILA officiel a déclenché la collecte avant son échéance et les sept notices ont été projetées via RabbitMQ. [Index officiel](https://www.ecologie.gouv.fr/ministres)

La collecte a publié sept notices et 23 fonctions étayées. Le parseur lit les périodes effectivement écrites et rattache chaque fonction à un organisme explicitement cité. La notice de Catherine Chabaud documente une activité de diffusion sur Europe 1 entre 2002 et 2005, puis de réalisation pour France Télévisions entre 2006 et 2007. Ces preuves laissent le statut contractuel et le secteur d’exercice indéterminés. La collecte se limite aux passages professionnels et à leurs localisateurs. [Notice ministérielle](https://www.ecologie.gouv.fr/catherine-chabaud) · [Conditions de réutilisation](https://www.ecologie.gouv.fr/mentions-legales)

Les fonctions répétées au même organisme sont distinguées par la précision minimale de leurs périodes. Un raffinement des dates conserve l’identifiant tant que les bornes qui distinguent les fonctions concordent. Les retraits du rôle d’origine couvrent les identifiants qui en dérivent. Une réécriture des bornes au niveau qui distingue deux mandats peut demander une rectification explicite.

Le site info.gouv.fr renvoie un challenge Cloudflare aux requêtes depuis ce runtime. Les notices nominatives de la Cour des comptes ont été écartées à cause de la clause d’accord préalable. L’échantillon Sénat et le champ professionnel d’AMO20 renseignent une profession sans documenter à eux seuls un employeur pendant une période. Ces limites s’appliquent à l’extension de la découverte, qui reste ciblée sur un fournisseur vérifié. [Mentions légales de la Cour des comptes](https://www.ccomptes.fr/fr/mentions-legales)

## Notices de l’espace presse de Bercy

Le manifeste vérifié ajoute deux notices et sept fonctions, en complément des sept notices découvertes auprès de la Transition écologique. À chaque collecte, le connecteur vérifie le titre nominatif et les passages professionnels dans la page HTML officielle. Il contrôle les dates portées par les métadonnées `article:published_time` et `article:modified_time`. Le pied de page publie la licence ouverte Etalab 2.0 et les mentions légales identifient le service de la communication du ministère comme responsable éditorial. [Mentions légales](https://presse.economie.gouv.fr/mentions-legales/)

La notice de Roland Lescure, publiée le 31 août 2023 et mise à jour le 22 septembre 2026, documente deux fonctions de direction chez Natixis Asset Management et Groupama Asset Management ainsi que deux responsabilités à l’Assemblée nationale. Les périodes reprennent leur précision d’origine. La notice de Clara Chappaz, publiée le 24 décembre 2024 et mise à jour le 18 février 2025, documente la direction commerciale de Vestiaire Collective, la direction de la mission French Tech et le secrétariat d’État chargé de l’intelligence artificielle et du numérique. La période chez Vestiaire Collective reste inconnue. [Notice Roland Lescure](https://presse.economie.gouv.fr/roland-lescure-114396/) · [Notice Clara Chappaz](https://presse.economie.gouv.fr/clara-chappaz-140607/)

Le BODACC permet de rattacher la fonction de direction exercée de 2006 à 2009 à l’unité légale Groupama Asset Management (SIREN `389522152`). L’avis du 25 juin 2008 donne la dénomination et le numéro d’immatriculation. Dans l’avis du 27 juin, la rubrique d’administration de la SICAV SECURI-GAN indique que Roland Lescure représentait Groupama Asset Management. La collecte compare en mémoire tous les champs structurés du siège social dans les deux avis. Elle conserve les métadonnées, les localisateurs et les empreintes des faits vérifiés. Une correction concordante du siège modifie ces empreintes. Le titre et la période viennent de la notice de Bercy, tandis que le statut contractuel reste indéterminé. [Immatriculation de Groupama Asset Management](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801102803) · [Administration de SECURI-GAN](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801121165) · [Licence ouverte du BODACC](https://www.data.gouv.fr/datasets/bodacc)

Lors de la qualification isolée, le poste déjà importé a gardé son identifiant et sa période 2006–2009. L’événement de résolution de l’unité légale a été publié dans RabbitMQ puis projeté dans Neo4j. La fiche de la personne, la navigation depuis l’organisation et les exports CSV et JSON ont restitué le SIREN et la recherche des transitions du privé vers le public a retrouvé le parcours. La fiche et l’export JSON ont affiché quatre références documentaires, dont les deux avis BODACC avec leurs localisateurs.

La collecte interroge uniquement ces deux identifiants d’avis. Une réponse manquante ou contradictoire retire l’attestation de la prochaine photographie et conserve la fonction biographique. La publication du SIREN dépend de la projection Entreprise et de l’autorisation de diffusion courante. Le même retrait de preuve s’applique que pour WWF France. L’identité juridique des autres employeurs privés de ces deux notices reste à corroborer. L’accès direct aux pages sélectionnées a été vérifié avec le client de collecte. L’API WordPress renvoie HTTP 401 et la couverture du plan de site reste à qualifier. Les deux notices sont sélectionnées dans le manifeste.

L’import et la projection RabbitMQ du manifeste ont restitué quatre notices et onze fonctions sur la copie intégrée. La recherche d’une transition du privé vers le public retrouve Roland Lescure avec des bornes datées. La fonction de Clara Chappaz chez Vestiaire Collective demeure visible avec ses dates inconnues. Son parcours est écarté de ce filtre chronologique.

La notice de Serge Papin ajoute deux fonctions documentées par le ministère de l’Agriculture. Le paragraphe nominatif de la section « Les parcours des co-présidents » documente la présidence-direction générale de Système U depuis 2005. Le chapeau atteste la coprésidence d’un atelier des États généraux de l’alimentation en 2017, au titre de cette consultation gouvernementale. Les bornes de la coprésidence restent inconnues. L’import conserve les faits et une référence attribuée qui indique où les vérifier. [Article du ministère de l’Agriculture (agriculture.gouv.fr)](https://agriculture.gouv.fr/egalim-rendre-les-prix-dachat-des-produits-agricoles-plus-remunerateurs-pour-les-agriculteurs) · [Mentions légales du ministère de l’Agriculture (agriculture.gouv.fr)](https://agriculture.gouv.fr/mentions-legales)

Deux avis BODACC du 2 août 2017 documentent le même mandat de président du conseil d’administration et directeur général sous les dénominations Système U Centrale Nationale puis Coopérative U Enseigne, pour le SIREN `304602956`. Le communiqué ministériel de 2020 emploie le terme « ancien ». L’avis de 2018 identifie le successeur et sa date de modification au registre. La date de départ de Serge Papin reste inconnue dans le parcours importé. La fonction demeure documentée si les avis de 2017 ne permettent plus de vérifier le SIREN. [Avis Système U Centrale Nationale](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461424) · [Avis de changement de dénomination](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461446) · [Avis de modification des représentants](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201801355221) · [Communiqué du ministère de l’Agriculture](https://agriculture.gouv.fr/julien-denormandie-et-agnes-pannier-runacher-ont-reuni-le-comite-de-suivi-des-relations-0)

Le connecteur a vérifié la notice et les deux avis sur les sources officielles. Un rôle modifié ou un SIREN discordant dans le BODACC écarte le rattachement juridique. Un paragraphe nominatif déplacé en dehors de la section biographique est rejeté.

Sur la copie de qualification, les deux fonctions ont été projetées après import des sources officielles et livraison par RabbitMQ. L’import du registre courant a rendu le SIREN 304602956 visible depuis l’organisation, dans la recherche des parcours mixtes et dans les exports CSV et JSON. Les deux avis et la référence ministérielle restent consultables. La référence à l’article ministériel est un lien attribué, sans reprise textuelle. Le retrait temporaire de chaque avis sur la copie a masqué le SIREN dans la navigation inverse et l’export tout en conservant la fonction. La date de départ reste inconnue, ce qui exclut cette fonction de la recherche des transitions strictement datées.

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

Les 208 fiches canoniques de la copie se répartissent entre 130 rapprochements DILA–JORF, 77 HATVP–Parlement et un rapprochement Sénat–biographie. Les preuves DILA–JORF documentent des nominations. Le compteur de plusieurs expériences provenant de différentes sources exige des fonctions sur ces sources et reste à zéro dans le sous-ensemble DILA. Aucune association directe DILA–HATVP ou HATVP–JORF n’a été confirmée par les preuves examinées.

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
