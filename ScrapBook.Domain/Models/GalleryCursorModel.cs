namespace ScrapBook.Domain.Models;

public sealed record GalleryCursorModel(DateTime ReceivedAt, long RecordId, short Position);
