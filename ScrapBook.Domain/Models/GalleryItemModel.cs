namespace ScrapBook.Domain.Models;

public sealed record GalleryItemModel(
    long RecordId,
    long? FileId,
    short Position,
    string Category,
    string MediaType,
    DateTime ReceivedAt,
    string SenderName,
    string? Caption,
    string? Text,
    string? ProcessingState,
    bool HasImage,
    bool HasThumbnail,
    bool HasPlayback,
    decimal? DurationSeconds)
{
    public string? PhotoBucket { get; init; }
    public string? ImageObjectKey { get; init; }
    public string? ImageVersionId { get; init; }
    public string? ThumbnailObjectKey { get; init; }
    public string? ThumbnailVersionId { get; init; }
}
