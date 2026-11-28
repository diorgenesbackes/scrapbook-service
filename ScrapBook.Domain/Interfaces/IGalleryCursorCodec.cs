using ScrapBook.Domain.Models;

namespace ScrapBook.Domain.Interfaces;

public interface IGalleryCursorCodec
{
    string Encode(long accountId, long eventId, string filter, GalleryCursorModel boundary);
    GalleryCursorModel? Decode(string cursor, long accountId, long eventId, string filter);
}
