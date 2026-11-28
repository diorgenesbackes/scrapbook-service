namespace ScrapBook.Domain.Responses;

public sealed record GalleryItemResponse(
    string Id,
    string RecordId,
    string Category,
    string MediaType,
    string ReceivedAt,
    string SenderName,
    string? Caption,
    string State,
    string? Text,
    decimal? DurationSeconds);
