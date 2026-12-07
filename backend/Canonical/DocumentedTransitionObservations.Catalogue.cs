namespace Demotrack.Canonical;

internal sealed partial class DocumentedTransitionObservations
{
    private static readonly Transition[] Transitions =
    [
        new("najat-vallaud-belkacem", "Najat", "Vallaud-Belkacem",
            "Biographie jointe au communiqué, titre et fonctions ministérielles (2014–2017)",
            Former: new(
                "education-minister", "Ministre de l’Éducation nationale, de l’Enseignement supérieur et de la Recherche",
                "ministerial_office", "education-ministry", "Ministère de l’Éducation nationale",
                "ministère", "public", new DateOnly(2014, 8, 26), new DateOnly(2017, 5, 17),
                "Historique (rico:history), nomination et départ du ministère",
                "A été subalterne de (rico:wasSubordinateTo), Ministère de l’Éducation nationale",
                new RoleDocument("archives-nationales-051975",
                    new Uri("https://rdf.archives-nationales.culture.gouv.fr/garance/entities/agent/051975/"),
                    "Archives nationales",
                    "France. Cabinet de Najat Vallaud-Belkacem, ministre de l’Éducation nationale, de l’Enseignement supérieur et de la Recherche (2014-2017)",
                    "", PublishedOn: null, "#contenu",
                    [
                        new(".header-id > span", "^051975$"),
                        new("h1.header-title", @"^France\. Cabinet de {person}, {title} \({years}\)$"),
                        new(".entity-predicate-values p", @"^{person} est nommée {title} .+? par décret du {start}\.", "rico:history"),
                        new(".entity-predicate-values p", @"^Suite aux élections présidentielles 2017, elle quitte ses fonctions le {end}\.", "rico:history"),
                        new(".entity-predicate-values-value", @"^France\. {organization} \(1828-\.{4}\)$", "rico:wasSubordinateTo")
                    ]),
                [
                    "https://www.education.gouv.fr/passation-de-pouvoir-entre-najat-vallaud-belkacem-et-jean-michel-blanquer-452922",
                    "https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000029405481"
                ]),
            Later: new(
                "association-president", "Présidente", "association_governance", "france-terre-d-asile", "France terre d’asile",
                "association", "private", new DateOnly(2022, 7, 2), null,
                "Communiqué, assemblée générale du 2 juillet 2022 et annonce de l’élection à la présidence",
                "Communiqué, titre et mention de l’association lors de son assemblée générale",
                new RoleDocument("france-terre-d-asile-najat-vallaud-belkacem-2022-07-02",
                    new Uri("https://www.france-terre-asile.org/communiques-presse/communiques-de-presse/france-terre-d-asile-renouvelle-son-conseil-d-administration-et-se-donne-une-nouvelle-presidente-najat-vallaud-belkacem"),
                    "France terre d’asile",
                    "France terre d’asile renouvelle son conseil d’administration et se donne une nouvelle présidente, Najat Vallaud-Belkacem",
                    "", new DateOnly(2022, 7, 2), "#gk-component .item-page .gk-article",
                    [
                        new("h1", "^{organization} .+ une nouvelle {title}, {person}$"),
                        new("p", @"^Paris \| Le {start}$"),
                        new("p", @"^Lors de son assemblée générale du {start}, {organization} .+? de {person}, ancienne ministre,"),
                        new("p", @"^Temps fort de ce rendez-vous:\s+l'élection de Madame {person} à la présidence de l'association,")
                    ]),
                [], Publisher: new("france-terre-d-asile-index-egalite-2022",
                    new Uri("https://www.france-terre-asile.org/images/Index_%C3%A9galit%C3%A9_pro_H-F_2022_VF.pdf"),
                    "784547507", new DateOnly(2023, 2, 22),
                    "Déclaration de l’index de l’égalité professionnelle au titre de 2022",
                    "Page 1, périmètre retenu, champs « Raison sociale » et « Siren »", Page: 1,
                    @"\braison sociale {organization} siren {siren} code naf\b",
                    @"\bdeclaration du 22 02 2023 pour le siren {siren} et l annee 2022\b")),
            Biography: new(new Uri("https://www.france-terre-asile.org/images/Biographie_Najat_Vallaud-Belkacem.pdf"),
                "a[href]", "^CV de {person}$", Pages: 1,
                "^biographie {person} .+? a successivement exerce les fonctions de .+? puis de {title} pendant 3 ans {years} ")),
        new("cecile-duflot", "Cécile", "Duflot",
            "Biographie publiée par Oxfam France, mandat de députée de la 6e circonscription de Paris et prise de direction",
            Former: new(
                "paris-6-deputy", "Députée de la 6e circonscription de Paris", "parliamentary_mandate",
                "assemblee-nationale", "Assemblée nationale", "chambre parlementaire", "public",
                new DateOnly(2014, 5, 3), new DateOnly(2017, 6, 20),
                "PA588872, rubrique Mandat, PM701032, reprise du mandat parlementaire et fin de législature",
                "Rubrique « Fonctions à l’Assemblée nationale »",
                new RoleDocument("assemblee-nationale-PA588872-fonctions",
                    new Uri("https://www.assemblee-nationale.fr/dyn/deputes/PA588872/fonctions?archive=oui"),
                    "Assemblée nationale", "Fonctions (archives) de Cécile Duflot, Paris (6e circonscription)",
                    "", PublishedOn: null, "#main",
                    [
                        new("[data-acteur-id='PA588872'] + h1", @"^Mme {person}$"),
                        new("span._big", @"^Paris \(6e circonscription\)$"),
                        new("#embedFrame .bloc-title span", @"^Fonctions à l'{organization}$"),
                        new("span[data-id='PM701032']", @"^14e législature : Élue le 20 juin 2012 - Mandat du {start} \(reprise de l'exercice du mandat d'un ancien membre du Gouvernement\) au {end} \(Fin de législature\)$")
                    ]),
                [], SourceRecordId: "PM701032"),
            Later: new(
                "association-director", "Directrice générale", "association_management", "oxfam-france", "Oxfam France",
                "association", "private", new DateOnly(2018, 6, 15), null,
                "Article, titre et premier paragraphe, prise de la direction générale le 15 juin 2018",
                "Article, titre et organisme de publication",
                new RoleDocument("oxfam-france-cecile-duflot-2019-06-13",
                    new Uri("https://www.oxfamfrance.org/oxfam-qui-sommes-nous/cecile-duflot-directrice-generale-doxfam-france/"),
                    "Oxfam France", "Cécile Duflot, directrice générale d’Oxfam France",
                    "", new DateOnly(2019, 6, 13), "#page",
                    [
                        new("h1.entry-title", @"^{person}, {title} d'{organization}$"),
                        new("article#post-14181 .post-main > header time.published", @"^{published}$"),
                        new(".entry-content p", @"^Le {start}, {person} a pris la direction générale d'{organization},"),
                        new(".entry-content p", @"\belle est élue dans le même temps députée de la sixième circonscription de Paris, mandat qu'elle occupe jusqu'en juin 2017\.$"),
                        new("#secondary .fondVertfonceSidebar .titreSidebar", @"^Biographie de {person}$")
                    ]),
                [], Publisher: new("oxfam-france-comptes-certifies-2024-2025",
                    new Uri("https://www.oxfamfrance.org/app/uploads/2026/09/Rapport-de-la-Commissaire-aux-Comptes-2024-2025-Oxfam-France.pdf"),
                    "349889154", PublishedOn: null, "Rapport du commissaire aux comptes sur les comptes annuels 2024–2025",
                    "Page 3, cartouche « Oxfam France », « Association loi 1901 » et SIRET", Page: 3,
                    @"\b{organization} association loi 1901 siege social 62 bis avenue parmentier 75011 paris siret {siret} rapport du commissaire aux comptes sur les comptes annuels exercice clos au 31 03 2025\b",
                    Siret: "34988915400101")),
            Biography: new(new Uri("https://www.oxfamfrance.org/app/uploads/2019/06/Oxfam_Cecile-Duflot_Biographie.pdf"),
                "#secondary .fondVertfonceSidebar a[href]", "^Télécharger$", Pages: 2,
                @"\bjusqu en juin 2017 elle est deputee de la 6\s?eme circonscription de paris avant de quitter la vie politique\b",
                @"\ble {start} {person} a pris la direction generale d {organization} et poursuit ainsi\b"))
    ];
}
