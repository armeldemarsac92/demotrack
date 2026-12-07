# Corroboration biographique par le BODACC

Le manifeste [biographies-bodacc.json](../backend/Data/biographies-bodacc.json) rattache deux avis à une fonction déjà vérifiée dans une notice biographique. Chaque entrée précise l’identité, la notice institutionnelle, la fonction et les références officielles. L’ajout d’un cas couvert par ces critères passe par les données du manifeste. [API BODACC de la DILA](https://www.data.gouv.fr/dataservices/api-bulletin-officiel-des-annonces-civiles-et-commerciales-bodacc)

- Le nom de l’employeur dans la notice doit correspondre à la dénomination ou au nom commercial d’une unité légale corroborée. Un alias exige une référence de qualification et une dénomination légale correspondante dans le BODACC. L’alias « Système U » s’applique ici à la centrale nationale. [Cour de cassation, pourvoi 18-15.431](https://www.legifrance.gouv.fr/juri/id/JURITEXT000041490472)
- Pour un mandat, les deux avis attestent le même SIREN, la même forme juridique et le même intitulé de mandat associé au nom complet. Une dénomination différente exige un changement de dénomination explicite dans le second avis.
- Pour une représentation, l’avis de la contrepartie nomme la personne et la société représentée dans la même mention. Les deux avis portent des SIREN distincts et les champs structurés des sièges concordent. La notice biographique fournit le titre et la période de l’expérience. Le statut contractuel reste indéterminé.
- La période de la notice doit couvrir les avis. Les dates nominatives d’entrée en fonction et de modification sont vérifiées selon leur sens et peuvent différer. Une mention de départ seule ne corrobore pas l’exercice d’un mandat. La date de publication et la date d’effet générale correspondent à des faits distincts.
- Le retrait cible le numéro stable de l’avis. Les références versionnées conservent leurs identifiants historiques. Un retrait existant d’une version couvre les versions ultérieures du même avis.

La lecture des deux références se fait en un appel avec un délai de 10 secondes et un plafond de 32 Kio. Le rattachement exige un avis original de création ou de modification et une seule personne morale dont le SIREN concorde avec le registre. Chaque graphie espacée du SIREN est comparée au même identifiant de neuf chiffres. Un avis manquant, incohérent ou illisible laisse la fonction documentée par sa notice institutionnelle seule.

## Qualification du 7 décembre 2026

Deux imports successifs, depuis la révision `d994e735` puis la version généralisée, ont lu les sources officielles et accepté 5 notices et 13 fonctions sur un Neo4j isolé. Dans chaque version, 2 fonctions disposent d’un SIREN corroboré par le BODACC. Les 4 références ont conservé leurs identifiants et leurs empreintes, leurs URL et leurs localisateurs. Les deux versions du HTML de la notice de Bercy observées ont des empreintes différentes. Les deux positions et leurs quatre preuves ont été retrouvées dans la collecte acceptée.

| Fonction | SIREN | Avis et éléments vérifiés |
| --- | --- | --- |
| Direction de Groupama Asset Management | `389522152` | [Immatriculation](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801102803) et [représentation](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200801121165) |
| Direction de Système U | `304602956` | [Mandat sous l’ancienne dénomination](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461424) et [changement de dénomination](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201701461446) |

Le même vérificateur a accepté deux mandats sur des documents officiels supplémentaires, à partir de références de qualification absentes du manifeste livré. La vérification a porté sur la lecture DILA et la corroboration documentaire. [Document d’enregistrement annuel d’Orange déposé auprès de l’AMF et publié par la SEC](https://www.sec.gov/Archives/edgar/data/1038143/000163462123000007/lo_urd2022.htm) · [Publication d’Enedis](https://www.enedis.fr/presse/marianne-laigneau-est-renouvelee-dans-ses-fonctions-de-presidente-du-directoire-denedis-pour)

| Mandat | SIREN | Avis |
| --- | --- | --- |
| Direction générale d’Orange, Christel Heydemann | `380129866` | [22 avril 2022](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202200792248) et [7 juin 2022](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202201102934) |
| Présidence du directoire d’Enedis, Marianne Laigneau | `444608442` | [17 juin 2021](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202101174202) et [21 juin 2022](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202201193505) |

Sur les avis Orange, les variantes de qualification avec un employeur discordant pour la même personne, un autre SIREN, un autre intitulé ou une période hors des deux avis ont écarté le rattachement. Sur l’avis LVMH du 21 juin 2026, le parseur a écarté une mention d’administrateur partant. Deux annonces publiées le 2 janvier 2009 ont également servi à vérifier la lecture de la date d’effet distincte de la publication. [Avis de départ](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202601163185) · [Avis de réduction de capital](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200900011006) · [Avis de transformation](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200900011040)

Sur le Neo4j isolé, l’identité légale de Système U était d’abord visible. Après retrait de l’avis de changement de dénomination par son identifiant versionné, la collecte biographique a reçu une variante de cet avis officiel, modifiée uniquement en mémoire pour la qualification. La nouvelle mention contient une date d’entrée en fonction distincte de la date de modification conservée dans l’autre avis. La collecte a enregistré une nouvelle empreinte et la projection biographique a été reconstruite. La lecture publique de l’organisation écarte toujours le SIREN, la vérification des preuves et la reconstruction juridique le refusent, et le titre et le type de mandat restent documentés. Le même contrôle a confirmé le masquage avec un retrait hérité portant l’ancienne empreinte.

Une qualification complémentaire avec Neo4j 5.26.34 et RabbitMQ 4.4.1 a projeté les cinq notices et confirmé le reçu des deux fonctions rattachées à quatre avis. Après retrait par le numéro stable de l’avis de changement de dénomination de Système U, RabbitMQ a confirmé le rejeu de l’événement biographique. Le graphe conserve un seul reçu et l’API conserve la fiche en masquant le SIREN et l’identité légale dérivée.

Les cas Orange et Enedis qualifient le vérificateur documentaire. La recherche d’avis par SIREN, le suivi des rectificatifs et les transformations entre formes juridiques restent à traiter.
