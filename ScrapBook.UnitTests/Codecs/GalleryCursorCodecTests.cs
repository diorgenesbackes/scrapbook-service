using Microsoft.AspNetCore.DataProtection;
using ScrapBook.Api.Codecs;
using ScrapBook.Domain.Models;

namespace ScrapBook.UnitTests.Codecs;

public sealed class GalleryCursorCodecTests
{
    private static readonly GalleryCursorModel Boundary =
        new(new DateTime(2033, 2, 22, 15, 26, 41).AddTicks(6_530), 7_000_000_001, 3);

    [Fact]
    public void RoundTripsCivilPrecisionAndPositionAcrossCodecInstances()
    {
        var provider = new EphemeralDataProtectionProvider();
        var written = new GalleryCursorCodec(provider);
        var read = new GalleryCursorCodec(provider);

        var cursor = written.Encode(8, 42, "moment", Boundary);

        Assert.Equal(Boundary, read.Decode(cursor, 8, 42, "moment"));
    }

    [Theory]
    [InlineData(9, 42, "moment")]
    [InlineData(8, 43, "moment")]
    [InlineData(8, 42, "all")]
    [InlineData(8, 42, "testimonial")]
    public void RejectsCursorFromAnotherScope(long accountId, long eventId, string filter)
    {
        var codec = new GalleryCursorCodec(new EphemeralDataProtectionProvider());
        var cursor = codec.Encode(8, 42, "moment", Boundary);

        Assert.Null(codec.Decode(cursor, accountId, eventId, filter));
    }

    [Fact]
    public void RejectsModifiedCursorsAndCursorsForExistingEventListing()
    {
        var provider = new EphemeralDataProtectionProvider();
        var codec = new GalleryCursorCodec(provider);
        var cursor = codec.Encode(8, 42, "moment", Boundary);
        var replacement = cursor[20] == 'A' ? 'B' : 'A';
        var modified = cursor[..20] + replacement + cursor[21..];

        Assert.Null(codec.Decode(modified, 8, 42, "moment"));
        Assert.Null(codec.Decode("!", 8, 42, "moment"));
        Assert.Null(codec.Decode(new string('a', 513), 8, 42, "moment"));
        Assert.Null(codec.Decode(new EventCursorCodec(provider).Encode(8, 42), 8, 42, "moment"));
    }
}
