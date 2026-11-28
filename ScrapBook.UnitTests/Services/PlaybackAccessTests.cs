using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ScrapBook.Api.Codecs;
using ScrapBook.Api.ExceptionHandlers;
using ScrapBook.Application.Services;
using ScrapBook.Domain.Entities;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Models;
using ScrapBook.Domain.Requests;
using ScrapBook.Domain.Responses;

namespace ScrapBook.UnitTests.Services;

public sealed class PlaybackAccessTests
{
    private const string Bucket = "scrapbook-media";
    private const string AudioKey = "submissions/transcode-output/101/47a30fd4c9314fbb84b6440cd832b9f2/playback.m4a";
    private const string VideoKey = "submissions/transcode-output/101/47a30fd4c9314fbb84b6440cd832b9f2/playback.mp4";
    private readonly EventGalleryAccessRepositoryStub events = new() { Read = () => Event() };
    private readonly EventGalleryRepositoryStub gallery = new();
    private readonly EventTestTimeProvider clock = new() { Now = DateTimeOffset.Parse("2033-02-28T03:00:00.789Z") };
    private readonly GalleryMediaSignerStub signer = new();
    private EventGalleryService Service => new(events, gallery, new GalleryCursorCodec(new EphemeralDataProtectionProvider()), clock, signer);

    [Theory]
    [InlineData("audio", AudioKey, "audio/mp4")]
    [InlineData("video", VideoKey, "video/mp4")]
    public async Task GrantsOnlyTheCurrentVersionWithCanonicalContentTypeAndBoundedLifetimeAsync(
        string mediaType, string key, string contentType)
    {
        var row = Playback(mediaType);
        gallery.Detail = row;
        gallery.Items = [row];

        var page = await Service.ListAsync(8, "42", null, null, CancellationToken.None);
        var detail = await Service.GetAsync(8, "42", "file-101", CancellationToken.None);
        Assert.Null(Assert.Single(page.Items).Thumbnail);
        Assert.Equal("available", detail.State);
        Assert.Equal(12.345678m, detail.DurationSeconds);
        Assert.Null(detail.Text);
        Assert.Empty(signer.Requests);

        var initial = await GrantAsync();
        var (media, expiresAt) = Assert.Single(signer.Requests);
        Assert.Equal(new GalleryMediaObjectModel(Bucket, key, "active-v2"), media);
        Assert.Equal(expiresAt, initial.ExpiresAt);
        Assert.Equal(DateTimeOffset.Parse("2033-02-28T03:02:00Z"), expiresAt);
        Assert.Equal(contentType, initial.ContentType);
        Assert.Equal($"https://media.example.test/{key}?versionId=active-v2", initial.Url);

        clock.Now = expiresAt.AddMilliseconds(250);
        gallery.Detail = row with { PlaybackVersionId = "active-v3" };
        var renewal = await GrantAsync();

        Assert.Equal(new GalleryMediaObjectModel(Bucket, key, "active-v3"), signer.Requests[1].Media);
        Assert.Equal(DateTimeOffset.Parse("2033-02-28T03:04:00Z"), renewal.ExpiresAt);
        Assert.Equal($"https://media.example.test/{key}?versionId=active-v3", renewal.Url);
        Assert.Equal([(42L, 101L, false), (42L, 101L, false), (42L, 101L, false)], gallery.Finds);
        Assert.Equal(8, events.Reads.Count);
    }

    [Fact]
    public async Task RepresentsUnknownDurationAsNullWhenThePlaybackReferenceIsVerifiedAsync()
    {
        gallery.Detail = Playback("audio") with { DurationSeconds = null };

        var detail = await Service.GetAsync(8, "42", "file-101", CancellationToken.None);

        Assert.Equal("available", detail.State);
        Assert.Null(detail.DurationSeconds);
        Assert.Empty(signer.Requests);
    }

    [Theory]
    [InlineData("audio", "thumbnail")]
    [InlineData("video", "image")]
    [InlineData("video", "original")]
    [InlineData("photo", "playback")]
    public async Task RejectsVariantsOutsideTheItemContractAsync(string mediaType, string variant)
    {
        gallery.Detail = Playback(mediaType);

        var error = await Assert.ThrowsAsync<EventRequestValidationException>(() => GrantAsync(variant));

        Assert.Equal("variant", error.Field);
        await AssertProblemAsync(error, 400, "REQUEST_VALIDATION_FAILED");
        Assert.Empty(signer.Requests);
    }

    [Theory]
    [InlineData("pending", "audio/mp4", "active-v2", "processing")]
    [InlineData("processing", "audio/mp4", "active-v2", "processing")]
    [InlineData("failed", "audio/mp4", "active-v2", "unavailable")]
    [InlineData("available", "audio/mp4", null, "unavailable")]
    [InlineData("available", "video/mp4", "active-v2", "unavailable")]
    public async Task RefusesUnavailablePlaybackWithoutSigningOrDisclosingDurationAsync(
        string processingState, string contentType, string? version, string detailState)
    {
        gallery.Detail = Playback("audio") with
        {
            ProcessingState = processingState,
            PlaybackContentType = contentType,
            PlaybackVersionId = version
        };

        var detail = await Service.GetAsync(8, "42", "file-101", CancellationToken.None);
        var error = await Assert.ThrowsAsync<GalleryMediaNotReadyException>(() => GrantAsync());

        Assert.Equal(detailState, detail.State);
        Assert.Null(detail.DurationSeconds);
        await AssertProblemAsync(error, 409, "GALLERY_MEDIA_NOT_READY");
        Assert.Empty(signer.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscardsPreparedGrantWhenAuthorizationChangesDuringSigningAsync(bool closed)
    {
        gallery.Detail = Playback("video");
        var sign = signer.Sign;
        signer.Sign = (media, token) =>
        {
            events.Read = () => closed ? Event(new DateTime(2033, 3, 1)) : null;
            return sign(media, token);
        };

        if (closed)
        {
            await Assert.ThrowsAsync<EventContentLockedException>(() => GrantAsync());
        }
        else
        {
            await Assert.ThrowsAsync<EventNotFoundException>(() => GrantAsync());
        }

        Assert.Single(signer.Requests);
        Assert.Equal([(8L, 42L), (8L, 42L)], events.Reads);
    }

    [Fact]
    public async Task PropagatesCancellationThroughPlaybackSigningAsync()
    {
        gallery.Detail = Playback("audio");
        var signing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        signer.Sign = async (_, token) =>
        {
            signing.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "https://media.example.test/discard";
        };
        using var cancellation = new CancellationTokenSource();

        var operation = GrantAsync(cancellationToken: cancellation.Token);
        var propagated = await signing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        Assert.Equal(cancellation.Token, propagated);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(signer.Requests);
    }

    private Task<GalleryMediaAccessResponse> GrantAsync(string variant = "playback", CancellationToken cancellationToken = default) =>
        Service.GrantAsync(8, "42", "file-101", new GalleryMediaAccessRequest(variant), cancellationToken);

    private static async Task AssertProblemAsync(Exception failure, int status, string code)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;

        Assert.True(await handler.TryHandleAsync(http, failure, CancellationToken.None));

        using var json = JsonDocument.Parse(body.ToArray());
        Assert.Equal(status, http.Response.StatusCode);
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    private static GalleryItemModel Playback(string mediaType) => new(73, 101, 1, "testimonial", mediaType,
        new DateTime(2033, 2, 22, 15, 26, 41), "Remetente", "Legenda", null, "available", false, false, 12.345678m)
    {
        PlaybackBucket = Bucket,
        PlaybackObjectKey = mediaType == "audio" ? AudioKey : VideoKey,
        PlaybackVersionId = "active-v2",
        PlaybackContentType = mediaType + "/mp4"
    };

    private static EventEntity Event(DateTime? openingDate = null) => new()
    {
        Id = 42,
        CreatorAccountId = 8,
        Code = "codigo-do-evento",
        Name = "Evento",
        OpeningMode = openingDate is null ? "immediate" : "scheduled",
        OpensAt = openingDate,
        AccessState = "flexible",
        AccessVersion = openingDate is null ? 1 : 2
    };
}
