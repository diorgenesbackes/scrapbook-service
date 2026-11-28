using ScrapBook.Domain.Models;

namespace ScrapBook.Domain.Interfaces;

public interface IGalleryMediaSigner
{
    Task<string?> SignAsync(GalleryMediaObjectModel media, DateTimeOffset expiresAt, CancellationToken cancellationToken);
}
