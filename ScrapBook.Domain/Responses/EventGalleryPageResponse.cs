namespace ScrapBook.Domain.Responses;

public sealed record EventGalleryPageResponse(
    IReadOnlyList<GalleryPageItemResponse> Items,
    string? NextCursor,
    bool HasMore);
