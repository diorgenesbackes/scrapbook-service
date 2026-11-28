using Microsoft.AspNetCore.DataProtection;
using ScrapBook.Api.Codecs;
using ScrapBook.Application.Services;
using ScrapBook.Domain.Entities;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Models;
using ScrapBook.Domain.Requests;
using ScrapBook.Domain.Responses;

namespace ScrapBook.UnitTests.Services;

public sealed class EventGalleryServiceTests
{
    private const string PhotoBucket = "scrapbook-photos";
    private const string ProcessingAttempt = "47a30fd4c9314fbb84b6440cd832b9f2";
    private static readonly DateTime ReceivedAt = new DateTime(2033, 2, 22, 15, 26, 41).AddTicks(6_530);
    private readonly EventGalleryAccessRepositoryStub events = new() { Read = () => Event() };
    private readonly EventGalleryRepositoryStub gallery = new();
    private readonly GalleryCursorCodec cursors = new(new EphemeralDataProtectionProvider());
    private readonly EventTestTimeProvider clock = new();
    private readonly GalleryMediaSignerStub signer = new();
    private EventGalleryService Service => new(events, gallery, cursors, clock, signer);

    [Fact]
    public async Task DeniesListAndDetailBeforeReadingGalleryWhenClosed()
    {
        events.Read = () => Event(openingDate: new DateTime(2033, 2, 28));
        clock.Now = DateTimeOffset.Parse("2033-02-28T02:59:59Z");

        await Assert.ThrowsAsync<EventContentLockedException>(() =>
            Service.ListAsync(8, "42", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<EventContentLockedException>(() =>
            Service.GetAsync(8, "42", "text-73", CancellationToken.None));

        Assert.Empty(gallery.Lists);
        Assert.Empty(gallery.Finds);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public async Task ReadsAtBrasiliaOpeningForEitherLinkedOwner(long accountId)
    {
        events.Read = () => Event(openingDate: new DateTime(2033, 2, 28));
        clock.Now = DateTimeOffset.Parse("2033-02-28T03:00:00Z");

        var page = await Service.ListAsync(accountId, "42", null, null, CancellationToken.None);

        Assert.Equal([(accountId, 42L), (accountId, 42L)], events.Reads);
        Assert.Equal((42L, null, null, 11), Assert.Single(gallery.Lists));
        Assert.Empty(page.Items);
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task DeniesListAndDetailWithoutMembershipBeforeReadingGallery()
    {
        events.Read = () => null;

        await Assert.ThrowsAsync<EventNotFoundException>(() =>
            Service.ListAsync(8, "42", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<EventNotFoundException>(() =>
            Service.GetAsync(8, "42", "text-73", CancellationToken.None));

        Assert.Empty(gallery.Lists);
        Assert.Empty(gallery.Finds);
    }

    [Fact]
    public async Task SplitsPhotoSetAndUsesItsFullChronologicalPositionInTheNextRead()
    {
        gallery.Items =
        [
            ..Enumerable.Range(50, 9).Select(id => Text(id)),
            Photo(73, 101, 1),
            Photo(73, 102, 2)
        ];

        var first = await Service.ListAsync(8, "42", null, null, CancellationToken.None);

        Assert.Equal(10, first.Items.Count);
        Assert.True(first.HasMore);
        var cursor = Assert.IsType<string>(first.NextCursor);
        Assert.Equal((42L, null, null, 11), Assert.Single(gallery.Lists));
        Assert.Equal(new GalleryCursorModel(ReceivedAt, 73, 1), cursors.Decode(cursor, 8, 42, "all"));
        Assert.Equal("file-101", first.Items.Last().Id);
        Assert.Equal("2033-02-22T15:26:41.000653", first.Items.Last().ReceivedAt);

        gallery.Items = [Photo(73, 102, 2), Photo(73, 103, 3)];
        var second = await Service.ListAsync(8, "42", "all", cursor, CancellationToken.None);

        Assert.Equal((42L, null, new GalleryCursorModel(ReceivedAt, 73, 1), 11), gallery.Lists[1]);
        Assert.Equal(["file-102", "file-103"], second.Items.Select(item => item.Id));
        Assert.All(second.Items, item =>
        {
            Assert.Equal("73", item.RecordId);
            Assert.Equal(first.Items.Last().SenderName, item.SenderName);
            Assert.Equal(first.Items.Last().Caption, item.Caption);
            Assert.Null(item.Thumbnail);
        });
        Assert.False(second.HasMore);
        Assert.Null(second.NextCursor);
    }

    [Theory]
    [InlineData("testimonial")]
    [InlineData("moment")]
    public async Task AppliesTheFilterAndRejectsCursorFromAnotherCategory(string category)
    {
        var incompatible = cursors.Encode(8, 42, "all", new GalleryCursorModel(ReceivedAt, 73, 1));

        var failure = await Assert.ThrowsAsync<EventRequestValidationException>(() =>
            Service.ListAsync(8, "42", category, incompatible, CancellationToken.None));

        Assert.Equal("cursor", failure.Field);
        Assert.Empty(gallery.Lists);
        await Service.ListAsync(8, "42", category, null, CancellationToken.None);
        Assert.Equal((42L, category, null, 11), Assert.Single(gallery.Lists));
    }

    [Fact]
    public async Task DiscardsListWhenPolicyClosesDuringRead()
    {
        gallery.Items = [Text(73)];
        gallery.DuringReadAsync = _ =>
        {
            events.Read = () => Event(openingDate: new DateTime(2033, 2, 28), accessVersion: 2);
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<EventContentLockedException>(() =>
            Service.ListAsync(8, "42", null, null, CancellationToken.None));

        Assert.Single(gallery.Lists);
        Assert.Equal([(8L, 42L), (8L, 42L)], events.Reads);
    }

    [Fact]
    public async Task ReturnsOnlyThePageReadUnderTheCurrentOpenVersion()
    {
        gallery.Items = [Text(73)];
        gallery.DuringReadAsync = _ =>
        {
            events.Read = () => Event(accessVersion: 2);
            if (gallery.Lists.Count == 2)
            {
                gallery.Items = [Text(74)];
            }

            return Task.CompletedTask;
        };

        var page = await Service.ListAsync(8, "42", null, null, CancellationToken.None);

        Assert.Equal("text-74", Assert.Single(page.Items).Id);
        Assert.Equal(2, gallery.Lists.Count);
        Assert.Equal(3, events.Reads.Count);
    }

    [Fact]
    public async Task DiscardsResultsWhenTheOpenVersionKeepsChanging()
    {
        gallery.Items = [Text(73)];
        events.Read = () => Event(accessVersion: events.Reads.Count);

        await Assert.ThrowsAsync<GalleryAccessChangedException>(() =>
            Service.ListAsync(8, "42", null, null, CancellationToken.None));

        Assert.Equal(2, gallery.Lists.Count);
        Assert.Equal(3, events.Reads.Count);
    }

    [Fact]
    public async Task DiscardsDetailWhenMembershipIsRevokedDuringRead()
    {
        gallery.Detail = Text(73);
        gallery.DuringReadAsync = _ =>
        {
            events.Read = () => null;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<EventNotFoundException>(() =>
            Service.GetAsync(8, "42", "text-73", CancellationToken.None));

        Assert.Equal((42L, 73L, true), Assert.Single(gallery.Finds));
        Assert.Equal([(8L, 42L), (8L, 42L)], events.Reads);
    }

    [Fact]
    public async Task ReturnsOnlyTheMatchingConfirmedTextDetail()
    {
        gallery.Detail = Text(73);

        var result = await Service.GetAsync(8, "42", "text-73", CancellationToken.None);

        Assert.Equal((42L, 73L, true), Assert.Single(gallery.Finds));
        Assert.Equal("text-73", result.Id);
        Assert.Equal("73", result.RecordId);
        Assert.Equal("Mensagem guardada", result.Text);
        Assert.Equal("available", result.State);
        Assert.Null(result.DurationSeconds);
        Assert.Equal([(8L, 42L), (8L, 42L)], events.Reads);
    }

    [Theory]
    [InlineData("text-73", 73, true)]
    [InlineData("file-101", 101, false)]
    public async Task ResolvesAnAbsentItemOnlyInTheAuthorizedEvent(string itemId, long lookupId, bool isText)
    {
        await Assert.ThrowsAsync<GalleryItemNotFoundException>(() =>
            Service.GetAsync(8, "42", itemId, CancellationToken.None));

        Assert.Equal((42L, lookupId, isText), Assert.Single(gallery.Finds));
    }

    [Theory]
    [InlineData("photo", "not_requested", false, false, false, "processing")]
    [InlineData("audio", "pending", false, false, false, "processing")]
    [InlineData("video", "processing", false, false, false, "processing")]
    [InlineData("photo", "failed", false, false, false, "unavailable")]
    [InlineData("photo", "available", true, false, false, "unavailable")]
    [InlineData("photo", "available", true, true, false, "available")]
    [InlineData("audio", "available", false, false, false, "unavailable")]
    [InlineData("video", "available", false, false, true, "available")]
    public async Task ShowsMediaStateAndSignsOnlyAvailablePhotoThumbnails(
        string mediaType, string processingState, bool image, bool thumbnail, bool playback, string expectedState)
    {
        var item = Photo(73, 101, 1) with
        {
            MediaType = mediaType,
            ProcessingState = processingState,
            HasImage = image,
            HasThumbnail = thumbnail,
            PhotoBucket = PhotoBucket,
            ImageObjectKey = image ? ObjectKey(101, "image") : null,
            ImageVersionId = image ? "image-v2" : null,
            ThumbnailObjectKey = thumbnail ? ObjectKey(101, "thumbnail") : null,
            ThumbnailVersionId = thumbnail ? "thumbnail-v2" : null,
            PlaybackBucket = playback ? PhotoBucket : null,
            PlaybackObjectKey = playback ? $"submissions/transcode-output/101/{ProcessingAttempt}/playback.mp4" : null,
            PlaybackVersionId = playback ? "playback-v2" : null,
            PlaybackContentType = playback ? "video/mp4" : null,
            DurationSeconds = playback ? 12m : null
        };
        gallery.Items = [item];
        gallery.Detail = item;

        var page = await Service.ListAsync(8, "42", null, null, CancellationToken.None);
        var detail = await Service.GetAsync(8, "42", "file-101", CancellationToken.None);

        var listed = Assert.Single(page.Items);
        Assert.Equal(expectedState, listed.State);
        if (mediaType == "photo" && expectedState == "available")
        {
            Assert.NotNull(listed.Thumbnail);
            Assert.Equal(ObjectKey(101, "thumbnail"), Assert.Single(signer.Requests).Media.ObjectKey);
        }
        else
        {
            Assert.Null(listed.Thumbnail);
            Assert.Empty(signer.Requests);
        }

        Assert.Equal(expectedState, detail.State);
        Assert.Null(detail.Text);
    }

    [Fact]
    public async Task PropagatesCallerCancellationDuringGalleryRead()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gallery.DuringReadAsync = token =>
        {
            entered.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var cancellation = new CancellationTokenSource();
        var pending = Service.ListAsync(8, "42", null, null, cancellation.Token);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(events.Reads);
    }

    [Fact]
    public async Task ListAsync_SignsThumbnailsForOnlyTheTenReturnedPhotos()
    {
        gallery.Items = Enumerable.Range(101, 11).Select(id => AvailablePhoto(id)).ToArray();

        var page = await Service.ListAsync(8, "42", "moment", null, CancellationToken.None);

        Assert.True(page.HasMore);
        Assert.NotNull(page.NextCursor);
        Assert.Equal(10, page.Items.Count);
        Assert.Equal(Enumerable.Range(101, 10).Select(id => ObjectKey(id, "thumbnail")),
            signer.Requests.Select(request => request.Media.ObjectKey));
        Assert.All(signer.Requests, request => Assert.Equal("thumbnail-v2", request.Media.VersionId));
        Assert.All(page.Items, item => Assert.NotNull(item.Thumbnail));
    }

    [Fact]
    public async Task ListAsync_KeepsAuthorizedItemsAndCursorWhenSigningFailsPartway()
    {
        gallery.Items = Enumerable.Range(101, 11).Select(id => AvailablePhoto(id)).ToArray();
        signer.Sign = (_, _) => signer.Requests.Count == 1
            ? Task.FromResult<string?>("https://media.example.test/signed-url")
            : Task.FromException<string?>(new GalleryMediaSigningUnavailableException());

        var page = await Service.ListAsync(8, "42", null, null, CancellationToken.None);

        Assert.True(page.HasMore);
        Assert.NotNull(page.NextCursor);
        Assert.Equal(Enumerable.Range(101, 10).Select(id => $"file-{id}"), page.Items.Select(item => item.Id));
        Assert.All(page.Items, item =>
        {
            Assert.Equal("available", item.State);
            Assert.Equal("Legenda do conjunto", item.Caption);
            Assert.Null(item.Thumbnail);
        });
    }

    [Theory]
    [InlineData("image", "image-v2")]
    [InlineData("thumbnail", "thumbnail-v2")]
    public async Task GrantAsync_SignsTheExactVariantAndRoundsExpiryDownInUtc(string variant, string version)
    {
        gallery.Detail = AvailablePhoto(101);
        clock.Now = DateTimeOffset.Parse("2033-02-28T00:00:00.9876543-03:00");
        var expectedExpiry = DateTimeOffset.Parse("2033-02-28T03:02:00Z");

        var response = await Service.GrantAsync(9, "42", "file-101", new GalleryMediaAccessRequest(variant),
            CancellationToken.None);

        var request = Assert.Single(signer.Requests);
        Assert.Equal(new GalleryMediaObjectModel(PhotoBucket, ObjectKey(101, variant), version), request.Media);
        Assert.Equal(expectedExpiry, request.ExpiresAt);
        Assert.Equal(expectedExpiry, response.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, response.ExpiresAt.Offset);
        Assert.Equal("image/jpeg", response.ContentType);
        Assert.Equal("https://media.example.test/" + ObjectKey(101, variant) + "?versionId=" + version, response.Url);
        Assert.Equal((42L, 101L, false), Assert.Single(gallery.Finds));
        Assert.Equal([(9L, 42L), (9L, 42L)], events.Reads);
    }

    [Fact]
    public async Task GrantAsync_DoesNotReadOrSignWhenEventIsClosed()
    {
        events.Read = () => Event(openingDate: new DateTime(2033, 2, 28));
        gallery.Detail = AvailablePhoto(101);

        await Assert.ThrowsAsync<EventContentLockedException>(() => GrantImageAsync());

        Assert.Empty(gallery.Finds);
        Assert.Empty(signer.Requests);
    }

    [Fact]
    public async Task GrantAsync_RejectsRenewalAfterMembershipIsRevoked()
    {
        gallery.Detail = AvailablePhoto(101);
        await GrantImageAsync();
        events.Read = () => null;

        await Assert.ThrowsAsync<EventNotFoundException>(() => GrantImageAsync());

        Assert.Single(gallery.Finds);
        Assert.Single(signer.Requests);
    }

    [Fact]
    public async Task GrantAsync_RejectsAnItemAbsentFromTheAuthorizedEvent()
    {
        await Assert.ThrowsAsync<GalleryItemNotFoundException>(() => GrantImageAsync());

        Assert.Equal((42L, 101L, false), Assert.Single(gallery.Finds));
        Assert.Empty(signer.Requests);
    }

    [Theory]
    [InlineData("pending", true, true, "image-v2", "thumbnail-v2")]
    [InlineData("failed", true, true, "image-v2", "thumbnail-v2")]
    [InlineData("available", false, true, null, "thumbnail-v2")]
    [InlineData("available", true, false, "image-v2", null)]
    [InlineData("available", true, true, null, "thumbnail-v2")]
    [InlineData("available", true, true, "image-v2", null)]
    public async Task GrantAsync_RequiresBothVersionedVariantsOfTheActiveProfile(
        string state, bool hasImage, bool hasThumbnail, string? imageVersion, string? thumbnailVersion)
    {
        gallery.Detail = AvailablePhoto(101) with
        {
            ProcessingState = state,
            HasImage = hasImage,
            HasThumbnail = hasThumbnail,
            ImageVersionId = imageVersion,
            ThumbnailVersionId = thumbnailVersion
        };

        await Assert.ThrowsAsync<GalleryMediaNotReadyException>(() => GrantImageAsync());

        Assert.Empty(signer.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("original")]
    [InlineData("playback")]
    public async Task GrantAsync_RejectsVariantsOutsideThePhotoContract(string? variant)
    {
        gallery.Detail = AvailablePhoto(101);

        var error = await Assert.ThrowsAsync<EventRequestValidationException>(() =>
            Service.GrantAsync(8, "42", "file-101", new GalleryMediaAccessRequest(variant), CancellationToken.None));

        Assert.Equal("variant", error.Field);
        Assert.Empty(signer.Requests);
    }

    [Fact]
    public async Task GrantAsync_ReportsUnavailableSignerAsADependencyFailure()
    {
        gallery.Detail = AvailablePhoto(101);
        signer.Sign = (_, _) => Task.FromException<string?>(new GalleryMediaSigningUnavailableException());

        await Assert.ThrowsAsync<GalleryMediaSigningUnavailableException>(() => GrantImageAsync());
    }

    [Fact]
    public async Task GrantAsync_RefusesAnArtifactRejectedByTheSigner()
    {
        gallery.Detail = AvailablePhoto(101);
        signer.Sign = (_, _) => Task.FromResult<string?>(null);

        await Assert.ThrowsAsync<GalleryMediaNotReadyException>(() => GrantImageAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SigningAsync_DiscardsUrlsWhenPolicyClosesBeforeReturningContent(bool list)
    {
        gallery.Detail = AvailablePhoto(101);
        gallery.Items = [gallery.Detail];
        signer.Sign = (_, _) =>
        {
            events.Read = () => Event(openingDate: new DateTime(2033, 2, 28), accessVersion: 2);
            return Task.FromResult<string?>("https://media.example.test/signed-url");
        };

        await Assert.ThrowsAsync<EventContentLockedException>(() => list
            ? Service.ListAsync(8, "42", null, null, CancellationToken.None)
            : GrantImageAsync());

        Assert.Single(signer.Requests);
        Assert.Equal([(8L, 42L), (8L, 42L)], events.Reads);
    }

    [Fact]
    public async Task GrantAsync_RepeatsTheReadAfterAnOpenPolicyChangeAndUsesOnlyTheCurrentVersion()
    {
        gallery.Detail = AvailablePhoto(101);
        var sign = signer.Sign;
        signer.Sign = (target, token) =>
        {
            events.Read = () => Event(accessVersion: 2);
            gallery.Detail = AvailablePhoto(101) with { ImageVersionId = "image-v3" };
            return sign(target, token);
        };

        var response = await GrantImageAsync();

        Assert.Equal(["image-v2", "image-v3"], signer.Requests.Select(request => request.Media.VersionId));
        Assert.EndsWith("?versionId=image-v3", response.Url);
        Assert.Equal(2, gallery.Finds.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SigningAsync_PropagatesCallerCancellationWithoutReturningUrls(bool list)
    {
        gallery.Detail = AvailablePhoto(101);
        gallery.Items = [gallery.Detail];
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        signer.Sign = async (_, token) =>
        {
            entered.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "https://media.example.test/signed-url";
        };
        using var cancellation = new CancellationTokenSource();
        Task operation = list ? Service.ListAsync(8, "42", null, null, cancellation.Token) : GrantImageAsync(cancellation.Token);

        var passedToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        Assert.Equal(cancellation.Token, passedToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(signer.Requests);
    }

    private Task<GalleryMediaAccessResponse> GrantImageAsync(CancellationToken cancellationToken = default) =>
        Service.GrantAsync(8, "42", "file-101", new GalleryMediaAccessRequest("image"), cancellationToken);

    private static GalleryItemModel AvailablePhoto(int fileId) => Photo(73, fileId, 1) with
    {
        ProcessingState = "available",
        HasImage = true,
        HasThumbnail = true,
        PhotoBucket = PhotoBucket,
        ImageObjectKey = ObjectKey(fileId, "image"),
        ImageVersionId = "image-v2",
        ThumbnailObjectKey = ObjectKey(fileId, "thumbnail"),
        ThumbnailVersionId = "thumbnail-v2"
    };

    private static string ObjectKey(int fileId, string variant) =>
        $"submissions/derived/{fileId}/{ProcessingAttempt}/{variant}.jpg";

    private static EventEntity Event(DateTime? openingDate = null, long accessVersion = 1) => new()
    {
        Id = 42,
        CreatorAccountId = 8,
        Code = "codigo-do-evento",
        Name = "Evento",
        OpeningMode = openingDate is null ? "immediate" : "scheduled",
        OpensAt = openingDate,
        AccessState = "flexible",
        AccessVersion = accessVersion
    };

    private static GalleryItemModel Text(long recordId) => new(recordId, null, 0, "testimonial", "text",
        ReceivedAt, "Remetente", null, "Mensagem guardada", null, false, false, null);

    private static GalleryItemModel Photo(long recordId, long fileId, short position) =>
        new(recordId, fileId, position, "moment", "photo", ReceivedAt, "Remetente", "Legenda do conjunto", null,
            "processing", false, false, null);
}
