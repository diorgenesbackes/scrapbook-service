using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;
using ScrapBook.Infrastructure.Persistence;

namespace ScrapBook.Infrastructure.Repositories;

public sealed class EventGalleryRepository(ScrapBookDbContext context, string? mediaBucket = null) : IEventGalleryRepository
{
    private const string EligibleRecord = """
        r.records_events_id = @eventId
            AND r.confirmed_at IS NOT NULL AND r.redacted_at IS NULL AND r.state <> 'rejected'
        """;

    private const string EligibleFile = """
        f.files_records_id = r.id AND f.kind = r.format
            AND f.validation_state = 'valid' AND f.confirmed_at IS NOT NULL
        """;

    private const string ItemProjection = """
        SELECT r.id AS "RecordId", item.file_id AS "FileId", item.position AS "Position",
            r.category AS "Category", r.format AS "MediaType", item.received_at AS "ReceivedAt",
            r.sender_name AS "SenderName", r.caption AS "Caption", item.message AS "Text",
            f.processing_state AS "ProcessingState",
            pair.photo_bucket IS NOT NULL AS "HasImage", pair.photo_bucket IS NOT NULL AS "HasThumbnail",
            playback.duration AS "DurationSeconds",
            pair.photo_bucket AS "PhotoBucket", pair.image_key AS "ImageObjectKey", pair.image_version AS "ImageVersionId",
            pair.thumbnail_key AS "ThumbnailObjectKey", pair.thumbnail_version AS "ThumbnailVersionId",
            playback.bucket AS "PlaybackBucket", playback.object_key AS "PlaybackObjectKey",
            playback.version_id AS "PlaybackVersionId", playback.media_type AS "PlaybackContentType"
        FROM selected_items AS item
        JOIN scrapbook.records AS r ON r.id = item.record_id
        LEFT JOIN scrapbook.files AS f ON f.id = item.file_id
        LEFT JOIN LATERAL (
            SELECT count(*) FILTER (WHERE photo.approved) AS photo_count,
                count(DISTINCT a.id) FILTER (WHERE photo.approved) AS photo_attempts,
                count(DISTINCT o.bucket) FILTER (WHERE photo.approved) AS photo_buckets,
                min(o.bucket) FILTER (WHERE photo.approved) AS photo_bucket,
                min(o.object_key) FILTER (WHERE photo.approved AND v.kind = 'image') AS image_key,
                min(o.version_id) FILTER (WHERE photo.approved AND v.kind = 'image') AS image_version,
                min(o.object_key) FILTER (WHERE photo.approved AND v.kind = 'thumbnail') AS thumbnail_key,
                min(o.version_id) FILTER (WHERE photo.approved AND v.kind = 'thumbnail') AS thumbnail_version
            FROM scrapbook.file_variants AS v
            JOIN scrapbook.storage_objects AS o ON o.id = v.file_variants_storage_objects_id
                AND o.storage_objects_files_id = f.id AND o.kind = 'derived' AND o.state = 'stored'
            JOIN scrapbook.processing_attempts AS a ON a.id = o.storage_objects_processing_attempts_id
                AND a.processing_attempts_files_id = f.id AND a.state = 'succeeded'
            JOIN scrapbook.processing_jobs AS j ON j.id = a.processing_attempts_processing_jobs_id
                AND j.processing_jobs_files_id = f.id AND j.profile_version = v.profile_version AND j.state = 'completed'
            CROSS JOIN LATERAL (
                SELECT j.kind = 'photo_prepare' AND a.provider = 'local'
                    AND v.kind IN ('image', 'thumbnail') AND v.media_type = 'image/jpeg'
                    AND a.output_prefix = 'submissions/derived/' || f.id || '/' || replace(a.request_key::text, '-', '') || '/'
                    AND o.object_key = a.output_prefix || v.kind || '.jpg'
                    AND octet_length(o.version_id) <= 1024
                    AND (@mediaBucket IS NULL OR o.bucket = @mediaBucket)
                    AND NOT EXISTS (
                        SELECT 1 FROM scrapbook.processing_attempts AS newer
                        WHERE newer.processing_attempts_processing_jobs_id = j.id AND newer.number > a.number
                    ) AS approved
            ) AS photo
            WHERE f.kind = 'photo' AND f.processing_state = 'available' AND v.file_variants_files_id = f.id
                AND v.profile_version = f.profile_version AND v.state = 'ready' AND v.ready_at IS NOT NULL
                AND v.media_type IS NOT NULL AND nullif(btrim(o.version_id), '') IS NOT NULL AND o.version_id <> 'null'
                AND v.kind IN ('image', 'thumbnail')
        ) AS ready ON TRUE
        LEFT JOIN LATERAL (
            SELECT ready.photo_bucket, ready.image_key, ready.image_version, ready.thumbnail_key, ready.thumbnail_version
            WHERE ready.photo_count = 2 AND ready.photo_attempts = 1 AND ready.photo_buckets = 1
        ) AS pair ON TRUE
        LEFT JOIN LATERAL (
            SELECT o.bucket, o.object_key, o.version_id, v.media_type, v.duration
            FROM scrapbook.file_variants AS v
            JOIN scrapbook.storage_objects AS o ON o.id = v.file_variants_storage_objects_id
                AND o.storage_objects_files_id = f.id AND o.kind = 'derived' AND o.state = 'stored'
            JOIN scrapbook.processing_attempts AS a ON a.id = o.storage_objects_processing_attempts_id
                AND a.processing_attempts_files_id = f.id AND a.state = 'succeeded' AND a.provider = 'mediaconvert'
            JOIN scrapbook.processing_jobs AS j ON j.id = a.processing_attempts_processing_jobs_id
                AND j.processing_jobs_files_id = f.id AND j.profile_version = v.profile_version
                AND j.kind = 'av_transcode' AND j.state = 'completed'
            WHERE f.kind IN ('audio', 'video') AND f.processing_state = 'available'
                AND v.file_variants_files_id = f.id AND v.profile_version = f.profile_version
                AND v.kind = 'playback' AND v.state = 'ready' AND v.ready_at IS NOT NULL
                AND v.location_removed IS TRUE
                AND (v.duration IS NULL OR (v.duration > 0 AND v.duration <> 'NaN'::numeric))
                AND (@mediaBucket IS NULL OR o.bucket = @mediaBucket)
                AND o.version_id ~ '[^[:space:]]' AND o.version_id <> 'null' AND octet_length(o.version_id) <= 1024
                AND octet_length(o.sha256) = 32
                AND char_length(a.provider_job_id) BETWEEN 1 AND 128 AND a.provider_job_id ~ '^[A-Za-z0-9_-]+$'
                AND a.output_prefix = 'submissions/transcode-output/' || f.id || '/' || replace(a.request_key::text, '-', '') || '/'
                AND NOT EXISTS (
                    SELECT 1 FROM scrapbook.processing_attempts AS newer
                    WHERE newer.processing_attempts_processing_jobs_id = j.id AND newer.number > a.number
                )
                AND (
                    (f.kind = 'audio' AND v.media_type = 'audio/mp4' AND v.container = 'm4a' AND v.audio_codec = 'aac'
                        AND v.video_codec IS NULL AND v.width IS NULL AND v.height IS NULL AND v.frame_rate_numerator IS NULL
                        AND o.object_key = a.output_prefix || 'playback.m4a')
                    OR (f.kind = 'video' AND v.media_type = 'video/mp4' AND v.container = 'mp4' AND v.video_codec = 'h264'
                        AND (v.audio_codec IS NULL OR v.audio_codec = 'aac')
                        AND v.width > 0 AND v.height > 0 AND v.frame_rate_numerator > 0
                        AND o.object_key = a.output_prefix || 'playback.mp4')
                )
        ) AS playback ON TRUE
        ORDER BY item.received_at, item.record_id, item.position
        """;

    public async Task<IReadOnlyList<GalleryItemModel>> ListAsync(
        long eventId, string? category, GalleryCursorModel? after, int limit, CancellationToken cancellationToken)
    {
        var parameters = new List<object>
        {
            new NpgsqlParameter("eventId", eventId), new NpgsqlParameter("limit", limit), MediaBucketParameter()
        };
        var categoryPredicate = string.Empty;
        if (category is not null)
        {
            parameters.Add(new NpgsqlParameter("category", category));
            categoryPredicate = "AND r.category = @category";
        }

        var boundaryPredicate = string.Empty;
        var positionPredicate = string.Empty;
        if (after is not null)
        {
            parameters.Add(new NpgsqlParameter("afterReceivedAt", NpgsqlDbType.Timestamp) { Value = after.ReceivedAt });
            parameters.Add(new NpgsqlParameter("afterRecordId", after.RecordId));
            parameters.Add(new NpgsqlParameter("afterPosition", after.Position));
            boundaryPredicate = "AND (r.received_at, r.id) >= (@afterReceivedAt, @afterRecordId)";
            positionPredicate = "AND (r.id <> @afterRecordId OR item.position > @afterPosition)";
        }

        return await ReadAsync($"""
            WITH selected_items AS MATERIALIZED (
                SELECT r.id AS record_id, r.received_at, item.file_id, item.position, NULL::varchar AS message
                FROM scrapbook.records AS r
                CROSS JOIN LATERAL (
                    SELECT NULL::bigint AS file_id, 0::smallint AS position WHERE r.format = 'text'
                    UNION ALL
                    SELECT f.id, f.position
                    FROM scrapbook.files AS f
                    WHERE {EligibleFile}
                ) AS item
                WHERE {EligibleRecord} {categoryPredicate} {boundaryPredicate} {positionPredicate}
                ORDER BY r.received_at, r.id, item.position
                LIMIT @limit
            )
            {ItemProjection}
            """, parameters.ToArray(), cancellationToken);
    }

    public async Task<GalleryItemModel?> FindAsync(long eventId, long itemId, bool isText, CancellationToken cancellationToken)
    {
        var item = isText ? $"""
            SELECT r.id AS record_id, r.received_at, NULL::bigint AS file_id, 0::smallint AS position, r.message
            FROM scrapbook.records AS r
            WHERE {EligibleRecord} AND r.format = 'text' AND r.id = @itemId
            """ : $"""
            SELECT r.id AS record_id, r.received_at, f.id AS file_id, f.position, NULL::varchar AS message
            FROM scrapbook.files AS f
            JOIN scrapbook.records AS r ON {EligibleFile}
            WHERE {EligibleRecord} AND f.id = @itemId
            """;
        var rows = await ReadAsync($"""
            WITH selected_items AS MATERIALIZED ({item})
            {ItemProjection}
            """, [new NpgsqlParameter("eventId", eventId), new NpgsqlParameter("itemId", itemId), MediaBucketParameter()], cancellationToken);
        return rows.SingleOrDefault();
    }

    private NpgsqlParameter MediaBucketParameter() =>
        new("mediaBucket", NpgsqlDbType.Varchar) { Value = (object?)mediaBucket ?? DBNull.Value };

    private async Task<List<GalleryItemModel>> ReadAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        try
        {
            return await context.Database.SqlQueryRaw<GalleryItemModel>(sql, parameters).ToListAsync(cancellationToken);
        }
        catch (NpgsqlException error) when (error.IsTransient
            || error is PostgresException { SqlState: PostgresErrorCodes.TooManyConnections })
        {
            throw new PostgresUnavailableException(error);
        }
    }
}
