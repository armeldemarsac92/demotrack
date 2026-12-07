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
                    "784547507", new DateOnly(2023, 2, 22), 2022,
                    "Déclaration de l’index de l’égalité professionnelle au titre de 2022",
                    "Page 1, périmètre retenu, champs « Raison sociale » et « Siren »")),
            Biography: new(new Uri("https://www.france-terre-asile.org/images/Biographie_Najat_Vallaud-Belkacem.pdf"),
                "^biographie {person} .+? a successivement exerce les fonctions de .+? puis de {title} pendant 3 ans {years} "))
    ];
}
