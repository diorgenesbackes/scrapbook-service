using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;

namespace ScrapBook.Api.Codecs;

public sealed class GalleryCursorCodec(IDataProtectionProvider provider) : IGalleryCursorCodec
{
    private const int PayloadLength = 35;
    private readonly IDataProtector protector = provider.CreateProtector("ScrapBook.Gallery.ReceivedAtRecordIdPositionAscending.v1");

    public string Encode(long accountId, long eventId, string filter, GalleryCursorModel boundary)
    {
        var payload = new byte[PayloadLength];
        BinaryPrimitives.WriteInt64BigEndian(payload, accountId);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(8), eventId);
        payload[16] = FilterCode(filter) ?? throw new ArgumentOutOfRangeException(nameof(filter));
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(17), boundary.ReceivedAt.Ticks);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(25), boundary.RecordId);
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(33), boundary.Position);
        return WebEncoders.Base64UrlEncode(protector.Protect(payload));
    }

    public GalleryCursorModel? Decode(string cursor, long accountId, long eventId, string filter)
    {
        if (cursor.Length is 0 or > 512 || FilterCode(filter) is not { } filterCode)
        {
            return null;
        }

        try
        {
            var protectedPayload = WebEncoders.Base64UrlDecode(cursor);
            if (WebEncoders.Base64UrlEncode(protectedPayload) != cursor)
            {
                return null;
            }

            var payload = protector.Unprotect(protectedPayload);
            if (payload.Length != PayloadLength || BinaryPrimitives.ReadInt64BigEndian(payload) != accountId ||
                BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(8)) != eventId || payload[16] != filterCode)
            {
                return null;
            }

            var ticks = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(17));
            var recordId = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(25));
            var position = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(33));
            return ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks &&
                recordId > 0 && position is >= 0 and <= 10
                ? new GalleryCursorModel(new DateTime(ticks, DateTimeKind.Unspecified), recordId, position)
                : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static byte? FilterCode(string filter) => filter switch
    {
        "all" => 0,
        "testimonial" => 1,
        "moment" => 2,
        _ => null
    };
}
