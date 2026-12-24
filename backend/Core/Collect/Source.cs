namespace Demotrack.Core.Collect;

// Un fichier proposé par un producteur. Archived : le nom désigne un contenu qui ne change plus,
// il n'est donc téléchargé qu'une fois.
internal sealed record RemoteFile(string ExternalId, string Url, DateOnly? PublishedOn = null, bool Archived = false);

// Un connecteur : où sont les fichiers, sous quelle licence, à quel rythme les contrôler.
internal abstract class Source
{
    internal abstract string Name { get; }
    internal abstract string License { get; }
    internal virtual TimeSpan Every => TimeSpan.FromDays(1);

    internal abstract Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token);

    // Date d'édition écrite dans le fichier, quand l'adresse ne la donne pas.
    internal virtual DateOnly? PublishedOn(Stream content) => null;
}

internal static class Registry
{
    internal static readonly IReadOnlyList<Source> Sources = [];
}
