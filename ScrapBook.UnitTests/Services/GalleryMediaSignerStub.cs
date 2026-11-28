using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;

namespace ScrapBook.UnitTests.Services;

internal sealed class GalleryMediaSignerStub : IGalleryMediaSigner
{
    public List<(GalleryMediaObjectModel Media, DateTimeOffset ExpiresAt)> Requests { get; } = [];
    public Func<GalleryMediaObjectModel, CancellationToken, Task<string?>> Sign { get; set; } = (media, _) =>
        Task.FromResult<string?>("https://media.example.test/" + media.ObjectKey + "?versionId=" + media.VersionId);

    public Task<string?> SignAsync(GalleryMediaObjectModel media, DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        Requests.Add((media, expiresAt));
        return Sign(media, cancellationToken);
    }
}
