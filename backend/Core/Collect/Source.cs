using Demotrack.Core.Reading;

namespace Demotrack.Core.Collect;

// Un fichier proposé par un producteur. Archived : le nom désigne un contenu qui ne change plus,
// il n'est donc téléchargé qu'une fois.
internal sealed record RemoteFile(string ExternalId, string Url, DateOnly? PublishedOn = null, bool Archived = false);

// L'édition en cours de lecture.
internal sealed record Edition(string ExternalId, string Url, DateOnly Date);

// Un connecteur : où sont les fichiers, sous quelle licence, à quel rythme les contrôler et comment les lire.
internal abstract class Source
{
    internal abstract string Name { get; }
    internal abstract string License { get; }
    internal virtual TimeSpan Every => TimeSpan.FromDays(1);

    internal abstract Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token);

    // À augmenter quand la lecture change : les lignes sont effacées et les fichiers conservés sont relus.
    internal abstract int ReaderVersion { get; }

    // Une mention est rendue avant les faits qui la citent, une activité avant ses participants.
    internal abstract IEnumerable<Row> Read(Stream content, Edition edition);

    // Date d'édition écrite dans le fichier, quand l'adresse ne la donne pas.
    internal virtual DateOnly? PublishedOn(Stream content) => null;
}

internal static class Registry
{
    internal static readonly IReadOnlyList<Source> Sources = [];
}
