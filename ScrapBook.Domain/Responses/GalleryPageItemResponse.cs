namespace ScrapBook.Domain.Responses;

public sealed record GalleryPageItemResponse(
    string Id,
    string RecordId,
    string Category,
    string MediaType,
    string ReceivedAt,
    string SenderName,
    string? Caption,
    string State,
    GalleryThumbnailResponse? Thumbnail);
