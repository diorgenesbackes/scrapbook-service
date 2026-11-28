namespace ScrapBook.Domain.Responses;

public sealed record GalleryMediaAccessResponse(string Url, DateTimeOffset ExpiresAt, string ContentType);
