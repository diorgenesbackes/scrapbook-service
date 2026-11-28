using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;

namespace ScrapBook.UnitTests.Services;

internal sealed class EventGalleryRepositoryStub : IEventGalleryRepository
{
    public List<(long EventId, string? Category, GalleryCursorModel? After, int Limit)> Lists { get; } = [];
    public List<(long EventId, long ItemId, bool IsText)> Finds { get; } = [];
    public IReadOnlyList<GalleryItemModel> Items { get; set; } = [];
    public GalleryItemModel? Detail { get; set; }
    public Func<CancellationToken, Task> DuringReadAsync { get; set; } = _ => Task.CompletedTask;

    public async Task<IReadOnlyList<GalleryItemModel>> ListAsync(long eventId, string? category,
        GalleryCursorModel? after, int limit, CancellationToken cancellationToken)
    {
        Lists.Add((eventId, category, after, limit));
        await DuringReadAsync(cancellationToken);
        return Items;
    }

    public async Task<GalleryItemModel?> FindAsync(long eventId, long itemId, bool isText,
        CancellationToken cancellationToken)
    {
        Finds.Add((eventId, itemId, isText));
        await DuringReadAsync(cancellationToken);
        return Detail;
    }
}
