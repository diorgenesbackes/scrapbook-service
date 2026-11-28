using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;
using ScrapBook.Infrastructure.Persistence;

namespace ScrapBook.Infrastructure.Repositories;

public sealed class EventGalleryRepository(ScrapBookDbContext context) : IEventGalleryRepository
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
            COALESCE(ready.image, FALSE) AS "HasImage", COALESCE(ready.thumbnail, FALSE) AS "HasThumbnail",
            COALESCE(ready.playback, FALSE) AS "HasPlayback", ready.duration AS "DurationSeconds"
        FROM selected_items AS item
        JOIN scrapbook.records AS r ON r.id = item.record_id
        LEFT JOIN scrapbook.files AS f ON f.id = item.file_id
        LEFT JOIN LATERAL (
            SELECT bool_or(v.kind = 'image') AS image, bool_or(v.kind = 'thumbnail') AS thumbnail,
                bool_or(v.kind = 'playback') AS playback, max(v.duration) FILTER (WHERE v.kind = 'playback') AS duration
            FROM scrapbook.file_variants AS v
            JOIN scrapbook.storage_objects AS o ON o.id = v.file_variants_storage_objects_id
                AND o.storage_objects_files_id = f.id AND o.kind = 'derived' AND o.state = 'stored'
            JOIN scrapbook.processing_attempts AS a ON a.id = o.storage_objects_processing_attempts_id
                AND a.state = 'succeeded'
            JOIN scrapbook.processing_jobs AS j ON j.id = a.processing_attempts_processing_jobs_id
                AND j.profile_version = v.profile_version AND j.state = 'completed'
            WHERE f.processing_state = 'available' AND v.file_variants_files_id = f.id
                AND v.profile_version = f.profile_version AND v.state = 'ready' AND v.ready_at IS NOT NULL
                AND v.media_type IS NOT NULL AND nullif(btrim(o.version_id), '') IS NOT NULL AND o.version_id <> 'null'
                AND (f.kind = 'photo' AND v.kind IN ('image', 'thumbnail') OR f.kind <> 'photo' AND v.kind = 'playback')
        ) AS ready ON TRUE
        ORDER BY item.received_at, item.record_id, item.position
        """;

    public async Task<IReadOnlyList<GalleryItemModel>> ListAsync(
        long eventId, string? category, GalleryCursorModel? after, int limit, CancellationToken cancellationToken)
    {
        var parameters = new List<object> { new NpgsqlParameter("eventId", eventId), new NpgsqlParameter("limit", limit) };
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
            """, [new NpgsqlParameter("eventId", eventId), new NpgsqlParameter("itemId", itemId)], cancellationToken);
        return rows.SingleOrDefault();
    }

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
