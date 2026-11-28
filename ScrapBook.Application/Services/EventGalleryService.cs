using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;
using ScrapBook.Domain.Requests;
using ScrapBook.Domain.Responses;

namespace ScrapBook.Application.Services;

public sealed class EventGalleryService(
    IEventRepository events, IEventGalleryRepository gallery, IGalleryCursorCodec cursors, TimeProvider clock,
    IGalleryMediaSigner? signer = null)
{
    private const int PageSize = 10;
    private const int MediaAccessSeconds = 120;
    private const string Available = "available";
    private const string Unavailable = "unavailable";
    private static readonly Meter Meter = new("ScrapBook.Gallery");
    private static readonly Counter<long> VariantInconsistencies =
        Meter.CreateCounter<long>("scrapbook.gallery.variant.inconsistencies", "{item}");

    public async Task<EventGalleryPageResponse> ListAsync(
        long accountId, string eventId, string? filter, string? cursor, CancellationToken cancellationToken)
    {
        var id = EventService.ParseEventId(eventId);
        var normalized = filter switch
        {
            null or "all" => "all",
            "testimonial" or "moment" => filter,
            _ => throw new EventRequestValidationException("filter")
        };
        var after = cursor is null ? null
            : cursors.Decode(cursor, accountId, id, normalized) ?? throw new EventRequestValidationException("cursor");
        var category = normalized == "all" ? null : normalized;
        return await ReadAuthorizedAsync(accountId, id, async token =>
        {
            var rows = await gallery.ListAsync(id, category, after, PageSize + 1, token);
            var items = await PreparePageItemsAsync(rows, token);
            if (rows.Count <= PageSize)
            {
                return new EventGalleryPageResponse(items, null, false);
            }

            var last = rows[PageSize - 1];
            var next = cursors.Encode(accountId, id, normalized, new(last.ReceivedAt, last.RecordId, last.Position));
            return new EventGalleryPageResponse(items, next, true);
        }, cancellationToken);
    }

    public Task<GalleryMediaAccessResponse> GrantAsync(
        long accountId, string eventId, string itemId, GalleryMediaAccessRequest request, CancellationToken cancellationToken)
    {
        var id = EventService.ParseEventId(eventId);
        var (item, isText) = ParseItemId(itemId);
        var variant = request.Variant is "thumbnail" or "image" ? request.Variant
            : throw new EventRequestValidationException("variant");
        return ReadAuthorizedAsync(accountId, id, async token =>
        {
            var row = await gallery.FindAsync(id, item, isText, token) ?? throw new GalleryItemNotFoundException();
            if (row.MediaType != "photo")
            {
                throw new EventRequestValidationException("variant");
            }

            if (DescribeState(row) != Available)
            {
                throw new GalleryMediaNotReadyException();
            }

            return await SignPhotoAsync(row, variant, token) ?? throw new GalleryMediaNotReadyException();
        }, cancellationToken);
    }

    public async Task<GalleryItemResponse> GetAsync(
        long accountId, string eventId, string itemId, CancellationToken cancellationToken)
    {
        var id = EventService.ParseEventId(eventId);
        var (item, isText) = ParseItemId(itemId);
        var row = await ReadAuthorizedAsync(accountId, id,
            token => gallery.FindAsync(id, item, isText, token), cancellationToken) ?? throw new GalleryItemNotFoundException();

        var state = DescribeState(row);
        var duration = state == Available && row.HasPlayback && row.MediaType is "audio" or "video"
            ? row.DurationSeconds : null;
        return new GalleryItemResponse(ItemId(row), Decimal(row.RecordId), row.Category, row.MediaType,
            FormatCivil(row.ReceivedAt), row.SenderName, row.Caption, state, isText ? row.Text : null, duration);
    }

    private async Task<T> ReadAuthorizedAsync<T>(
        long accountId, long eventId, Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        var initial = await RequireOpenAsync(accountId, eventId, cancellationToken);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            T result = default!;
            ExceptionDispatchInfo? failure = null;
            try
            {
                result = await read(cancellationToken);
            }
            catch (Exception error) when (error is GalleryItemNotFoundException or EventRequestValidationException
                or GalleryMediaNotReadyException or GalleryMediaSigningUnavailableException)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }

            var current = await RequireOpenAsync(accountId, eventId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (current == initial)
            {
                failure?.Throw();
                return result;
            }

            initial = current;
        }

        throw new GalleryAccessChangedException();
    }

    private async Task<long> RequireOpenAsync(long accountId, long eventId, CancellationToken cancellationToken)
    {
        var item = await events.FindLinkedAsync(accountId, eventId, cancellationToken) ?? throw new EventNotFoundException();
        if (EventOpeningService.DescribeContent(item, clock.GetUtcNow()).ContentState == "closed")
        {
            throw new EventContentLockedException();
        }

        return item.AccessVersion;
    }

    private async Task<GalleryPageItemResponse[]> PreparePageItemsAsync(
        IReadOnlyList<GalleryItemModel> rows, CancellationToken cancellationToken)
    {
        var items = rows.Take(PageSize).Select(RepresentPageItem).ToArray();
        if (signer is null)
        {
            return items;
        }

        var thumbnails = new GalleryThumbnailResponse?[items.Length];
        try
        {
            for (var index = 0; index < items.Length; index++)
            {
                if (items[index] is { MediaType: "photo", State: Available } &&
                    await SignPhotoAsync(rows[index], "thumbnail", cancellationToken) is { } access)
                {
                    thumbnails[index] = new GalleryThumbnailResponse(access.Url, access.ExpiresAt);
                }
            }
        }
        catch (GalleryMediaSigningUnavailableException)
        {
            return items;
        }

        for (var index = 0; index < items.Length; index++)
        {
            items[index] = items[index] with { Thumbnail = thumbnails[index] };
        }

        return items;
    }

    private async Task<GalleryMediaAccessResponse?> SignPhotoAsync(
        GalleryItemModel row, string variant, CancellationToken cancellationToken)
    {
        if (row is not { PhotoBucket: { } bucket, ImageObjectKey: { } image, ImageVersionId: { } imageVersion,
            ThumbnailObjectKey: { } thumbnail, ThumbnailVersionId: { } thumbnailVersion })
        {
            return null;
        }

        var target = variant == "image" ? new GalleryMediaObjectModel(bucket, image, imageVersion)
            : new GalleryMediaObjectModel(bucket, thumbnail, thumbnailVersion);
        var activeSigner = signer ?? throw new GalleryMediaSigningUnavailableException();
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().AddSeconds(MediaAccessSeconds).ToUnixTimeSeconds());
        var url = await activeSigner.SignAsync(target, expiresAt, cancellationToken);
        return url is null ? null : new GalleryMediaAccessResponse(url, expiresAt, "image/jpeg");
    }

    private static GalleryPageItemResponse RepresentPageItem(GalleryItemModel row) =>
        new(ItemId(row), Decimal(row.RecordId), row.Category, row.MediaType, FormatCivil(row.ReceivedAt),
            row.SenderName, row.Caption, DescribeState(row), null);

    private static string DescribeState(GalleryItemModel row)
    {
        if (row.MediaType == "text")
        {
            return Available;
        }

        if (row.ProcessingState == Available)
        {
            var ready = row.MediaType == "photo" ? row.HasImage && row.HasThumbnail : row.HasPlayback;
            if (ready)
            {
                return Available;
            }

            VariantInconsistencies.Add(1);
            return Unavailable;
        }

        return row.ProcessingState == "failed" ? Unavailable : "processing";
    }

    private static (long Id, bool IsText) ParseItemId(string itemId)
    {
        var isText = itemId.StartsWith("text-", StringComparison.Ordinal);
        if ((!isText && !itemId.StartsWith("file-", StringComparison.Ordinal)) ||
            !long.TryParse(itemId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || !itemId.AsSpan(5).SequenceEqual(Decimal(id)))
        {
            throw new EventRequestValidationException("itemId");
        }

        return (id, isText);
    }

    private static string ItemId(GalleryItemModel row) =>
        row.FileId is { } fileId ? "file-" + Decimal(fileId) : "text-" + Decimal(row.RecordId);

    private static string FormatCivil(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
}
