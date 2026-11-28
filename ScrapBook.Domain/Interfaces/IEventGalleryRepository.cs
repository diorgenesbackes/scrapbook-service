using ScrapBook.Domain.Models;

namespace ScrapBook.Domain.Interfaces;

public interface IEventGalleryRepository
{
    Task<IReadOnlyList<GalleryItemModel>> ListAsync(
        long eventId, string? category, GalleryCursorModel? after, int limit, CancellationToken cancellationToken);

    Task<GalleryItemModel?> FindAsync(long eventId, long itemId, bool isText, CancellationToken cancellationToken);
}
