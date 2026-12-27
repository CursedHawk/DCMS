using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Dcms.Shared.Data.Rls;

namespace Dcms.Shared.Data.Cms;

/// <summary>
/// One page of a collection, filtered and searchable, without loading anybody's draft.
///
/// <para><b>Why this exists.</b> The console listed a collection by fetching every item in it
/// <i>with its full draft JSON</i> — the only way to show a real title rather than a slug — and
/// then filtered in the browser. That is fine for the twelve events a venue has and is megabytes
/// for a blog: the payload grows with what authors have written, not with how many rows there
/// are, so it degrades quietly and in proportion to how much the tenant has used the product.
/// Projecting the title here costs one <c>-&gt;&gt;</c> per row and lets the page be a page.</para>
///
/// <para><b>Raw ADO, like <see cref="TagQueries"/> next door and for the same reason.</b> The
/// title comes out of a jsonb column under a key that is only known at query time, which no
/// LINQ expression can say and <c>SqlQuery</c> cannot project. Every input is a bound
/// parameter; the tenant is filtered explicitly rather than by the ambient query filter,
/// because raw SQL does not go through it.</para>
/// </summary>
public static class ContentListQueries
{
    /// <summary>Enough for a long scroll, small enough that no single response is a download.</summary>
    public const int MaxPageSize = 200;

    public const int DefaultPageSize = 50;

    /// <param name="Title">
    /// The item's first textual field, falling back to the slug. Tags are stripped: a RichText
    /// title field is markup, and a list that renders it raw shows an author their own
    /// <c>&lt;p&gt;</c>.
    /// </param>
    /// <param name="ScheduledPublishAt">
    /// When a queued publish will fire. Not a status — the enum is Draft/Published/Archived and
    /// an item waiting to go live is genuinely still a draft — but it is what the list shows and
    /// filters on, so it is reported alongside.
    /// </param>
    public sealed record ContentRow(
        Guid Id,
        string ContentType,
        string Slug,
        string Title,
        string Status,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? PublishedAt,
        DateTimeOffset? ScheduledPublishAt,
        string? ValuesJson = null);

    /// <param name="UpdatedAt">The last row's timestamp; paging continues strictly before it.</param>
    /// <param name="Id">
    /// The tiebreak. Two items saved in the same tick are ordinary — a bulk import writes a
    /// hundred — and a cursor on the timestamp alone would skip or repeat them across the break.
    /// </param>
    public sealed record Cursor(DateTimeOffset UpdatedAt, Guid Id);

    /// <summary>What a collection page is ordered by. Ties are broken by id, in the same direction.</summary>
    /// <summary><see cref="Field"/>: by one of the collection's own fields (a saved view's sort, #278).
    /// <see cref="Manual"/>: as the delivery API lists it when the collection was put in order by hand.</summary>
    public enum Sort { Updated, Title, Slug, Field, Manual }

    /// <summary>
    /// Where a sorted page ends: the order it belongs to, and the last row's sort key and id. A
    /// cursor is only meaningful under the order that produced it — "after 'Mango' by title" says
    /// nothing about where to resume by date — so it carries that order and the caller refuses
    /// one that does not match.
    /// </summary>
    /// <param name="Key">The last row's sort value: a round-trip timestamp, a title or a slug; for
    /// <see cref="Sort.Field"/> and <see cref="Sort.Manual"/>, how many rows came before (their
    /// values may be null, or of any type, so those orders page by offset).</param>
    public sealed record PageCursor(Sort Sort, bool Descending, string Key, Guid Id);

    public sealed record Page(IReadOnlyList<ContentRow> Items, PageCursor? NextCursor, int Total);

    /// <summary>
    /// The synthetic status the console filters on, which no column holds.
    /// </summary>
    public const string ScheduledStatus = "Scheduled";

    /// <summary>
    /// A page of one collection.
    /// </summary>
    /// <param name="titleField">
    /// The field to read the title from, chosen by the caller from the plugin's declared fields.
    /// Null falls back to the slug, which is what a content type with no textual field has.
    /// </param>
    /// <param name="itemIds">
    /// When given, the only items to consider — how the tag filter is applied, since which items
    /// carry a tag is a question <see cref="TagQueries"/> already answers.
    /// </param>
    public static async Task<Page> PageAsync(
        DbContext db,
        Guid tenantId,
        Guid instanceId,
        string? contentType,
        string? titleField,
        string? search,
        string? status,
        IReadOnlyCollection<Guid>? itemIds,
        Sort sort,
        bool descending,
        PageCursor? after,
        int limit,
        CancellationToken ct = default,
        ContentQuery? query = null)
    {
        var take = Math.Clamp(limit, 1, MaxPageSize);
        query ??= ContentQuery.None;
        if (sort == Sort.Field && query.SortField is null)
        {
            throw new ArgumentException("A field order names its field.", nameof(query));
        }

        // The title expression, used by both the projection and the search so the two can never
        // disagree about what a row is called.
        var title = titleField is null
            ? """i."Slug" """
            : """COALESCE(NULLIF(btrim(regexp_replace(v."DataJson" ->> @titleField, '<[^>]*>', '', 'g')), ''), i."Slug")""";

        const string PendingSchedule = """
            (SELECT min(sp."PublishAt") FROM cms.scheduled_publishes sp
              WHERE sp."ItemId" = i."Id" AND sp."Status" = 'Pending')
            """;

        var parameters = new List<(string, object?)>
        {
            ("@tenantId", tenantId),
            ("@instanceId", instanceId),
        };
        var filters = new List<string>();

        if (titleField is not null)
        {
            parameters.Add(("@titleField", titleField));
        }
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            filters.Add("""AND i."ContentType" = @contentType""");
            parameters.Add(("@contentType", contentType));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            // ILIKE with the wildcards bound into the value, never into the SQL. `\` escapes
            // itself first so a search for "100%" is a search for the characters rather than a
            // pattern that matches everything.
            filters.Add($"""AND (i."Slug" ILIKE @search OR {title} ILIKE @search)""");
            parameters.Add(("@search", $"%{Escape(search.Trim())}%"));
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (status == ScheduledStatus)
            {
                filters.Add($"""AND i."Status" <> 'Published' AND {PendingSchedule} IS NOT NULL""");
            }
            else
            {
                // Mirrors the console's rule exactly: a queued publish takes an unpublished item
                // out of its own status and into "Scheduled", so filtering for Draft must not
                // return the drafts that are already on their way out.
                filters.Add($"""
                    AND i."Status" = @status
                      AND (i."Status" = 'Published' OR {PendingSchedule} IS NULL)
                    """);
                parameters.Add(("@status", status));
            }
        }
        var compiler = new ContentFilterSql(query.Fields, title, parameters);
        if (query.Filter is { } viewFilter)
        {
            filters.Add("AND " + compiler.Compile(viewFilter));
        }
        if (itemIds is not null)
        {
            // An empty set has to become a filter that matches nothing, not an absent filter:
            // "no item carries this tag" and "no tag was asked for" are opposite answers.
            filters.Add("""AND i."Id" = ANY(@itemIds)""");
            parameters.Add(("@itemIds", itemIds.ToArray()));
        }

        var where = $"""
            WHERE i."TenantId" = @tenantId
              AND i."PluginInstanceId" = @instanceId
              {string.Join("\n              ", filters)}
            """;

        const string VersionJoin = """
            LEFT JOIN cms.content_versions v
                   ON v."Id" = COALESCE(i."CurrentDraftVersionId", i."PublishedVersionId")
            """;
        // Only a search, or an order by title, reads the title — so only they need the version
        // row to FIND the page. The count never orders anything, so only a search needs it there.
        //
        // Ordering by title is the one order no index serves: the title is a regexp over a jsonb
        // key known only at query time, so every row the filters keep is titled before the page
        // is cut. That is the price of a list sorted by what people read rather than by when it
        // changed, paid only by whoever asks for it; the default order still walks
        // ix_content_items_collection_recent and costs the page, not the collection.
        var countJoin = string.IsNullOrWhiteSpace(search) ? string.Empty : VersionJoin;
        var findJoin = sort == Sort.Title ? VersionJoin : countJoin;
        // A view's filter or field order reads every candidate's data: per-row primary-key
        // lookups (the lateral form below), never the COALESCE join RLS will not index.
        // Measured 2026-10-14 under RLS, 6,400 items (and 6,400 in another tenant), a loaded box:
        // default page 36 ms, an OR/AND filter 111 ms, a field sort 90 ms, both 252 ms (median).
        // ponytail: the count evaluates the filter a second time; cap it (as Dynamic Apps does at
        // 5,000) if collections grow an order of magnitude.
        if (ContentFilterSql.ReadsData(query.Filter))
        {
            countJoin = findJoin = PageVersionJoinText;
        }
        else if (sort == Sort.Field)
        {
            findJoin = PageVersionJoinText;
        }
        // Dressing the page needs each row's own version, by primary key. As a plain join the
        // planner hash-joined against a sequential scan of content_versions -- every tenant's
        // versions, several per item -- to title 51 rows. Two scalar subqueries, one per id
        // column, are per-row primary-key lookups. What does NOT work under RLS: any form that
        // compares "Id" to COALESCE(draft, published) -- the planner will not push that
        // expression below the policy's security barrier, so it can never be an index condition
        // and every row became a sequential scan (measured: 200 ms for 51 rows at 6,400 items).
        const string PageVersionJoin = PageVersionJoinText;

        var sortKey = sort switch
        {
            Sort.Field => compiler.Expression(query.SortField!, out var sortKind) is var e && sortKind != ContentFieldKind.Tags
                ? e : throw new Kernel.Views.ViewDefinitionException("Tags do not sort."),
            Sort.Title => title,
            Sort.Slug => """i."Slug" """,
            _ => """i."UpdatedAt" """,
        };
        var direction = descending ? "DESC" : "ASC";
        var nulls = sort == Sort.Field ? " NULLS LAST" : string.Empty;
        var orderBy = sort == Sort.Manual
            ? """ORDER BY i."Position" NULLS LAST, i."PublishedAt" DESC NULLS LAST, i."Id" """
            : $"""ORDER BY {sortKey} {direction}{nulls}, i."Id" {direction}""";

        var offset = 0;
        var byOffset = sort is Sort.Field or Sort.Manual;
        var keyset = after is null || byOffset
            ? string.Empty
            : $"""AND ({sortKey}, i."Id") {(descending ? "<" : ">")} (@cursorKey, @cursorId)""";
        if (after is { } cursor)
        {
            if (cursor.Sort != sort || cursor.Descending != descending)
            {
                throw new ArgumentException("The cursor belongs to a different order.", nameof(after));
            }
            if (byOffset)
            {
                offset = int.TryParse(cursor.Key, out var o) ? Math.Max(0, o) : 0;
            }
            else
            {
                parameters.Add(("@cursorKey", sort == Sort.Updated
                    ? DateTimeOffset.Parse(cursor.Key, null, System.Globalization.DateTimeStyles.RoundtripKind)
                    : cursor.Key));
                parameters.Add(("@cursorId", cursor.Id));
            }
        }

        // Find the page's ids first, then dress only those rows. In one SELECT, Postgres
        // evaluated the title (a regexp over the draft JSON) and the pending-schedule subquery
        // for EVERY item in the collection before sorting and taking 50: 537 ms mean per page at
        // 6,400 items (2026-09-26 load test). Now the inner query walks
        // ix_content_items_collection_recent and the cost follows the page, not the collection.
        var sql = $"""
            WITH page AS (
                SELECT i."Id"
                FROM cms.content_items i
                {findJoin}
                {where}
                  {keyset}
                {orderBy}
                LIMIT {take + 1} OFFSET {offset}
            )
            SELECT i."Id", i."ContentType", i."Slug", {title} AS title, i."Status",
                   i."UpdatedAt", i."PublishedAt", {PendingSchedule} AS scheduled_at,
                   {ColumnsSql(query, parameters)} AS values
            FROM page p
            JOIN cms.content_items i ON i."Id" = p."Id"
            {PageVersionJoin}
            {orderBy}
            """;

        var rows = await QueryAsync(db, sql, parameters, reader => new ContentRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetString(8)), ct);

        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;

        // Counted with the same filters and without the cursor, because "37 items" has to mean
        // "37 match what you asked for", not "37 are left below where you have scrolled".
        var countSql = $"""
            SELECT count(*)::int
            FROM cms.content_items i
            {countJoin}
            {where}
            """;

        var total = (await QueryAsync(db, countSql, parameters, r => r.GetInt32(0), ct)).FirstOrDefault();

        return new Page(
            page,
            hasMore ? new PageCursor(sort, descending, byOffset ? (offset + take).ToString() : KeyOf(page[^1], sort), page[^1].Id) : null,
            total);
    }

    /// <summary>The requested columns' values, by field key, as one jsonb object (null when none were asked for).</summary>
    private static string ColumnsSql(ContentQuery query, List<(string, object?)> parameters)
    {
        var pairs = new List<string>();
        foreach (var column in query.Columns.Distinct().Take(Kernel.Views.ViewDefinition.MaxColumns))
        {
            if (!query.Fields.TryGetValue(column, out var field)) continue;
            var n = pairs.Count;
            parameters.Add(($"@col{n}", column));
            parameters.Add(($"@colPath{n}", field.Path.ToArray()));
            pairs.Add($"@col{n}::text, v.\"DataJson\" #> @colPath{n}");
        }
        return pairs.Count == 0 ? "NULL::text" : $"jsonb_build_object({string.Join(", ", pairs)})::text";
    }

    private static string KeyOf(ContentRow row, Sort sort) => sort switch
    {
        Sort.Title => row.Title,
        Sort.Slug => row.Slug,
        _ => row.UpdatedAt.ToString("O"),
    };

    /// <summary>Each row's own version, by primary key (see <see cref="PageAsync"/> for why this form).</summary>
    private const string PageVersionJoinText = """
        LEFT JOIN LATERAL (
            SELECT COALESCE(
                (SELECT d."DataJson" FROM cms.content_versions d WHERE d."Id" = i."CurrentDraftVersionId"),
                (SELECT p."DataJson" FROM cms.content_versions p WHERE p."Id" = i."PublishedVersionId")) AS "DataJson"
        ) v ON true
        """;

    /// <summary>
    /// A saved view's part of a page (#278): its filter, the field it sorts by and the columns it
    /// shows, over the collection's <paramref name="Fields"/> (see <see cref="ContentFilterSql"/>).
    /// </summary>
    public sealed record ContentQuery(
        IReadOnlyDictionary<string, ContentField> Fields,
        Kernel.Views.ViewFilter? Filter = null,
        string? SortField = null,
        IReadOnlyList<string>? ColumnList = null)
    {
        public static readonly ContentQuery None = new(new Dictionary<string, ContentField>());
        public IReadOnlyList<string> Columns => ColumnList ?? [];
    }

    /// <param name="Instance">The plugin instance the item belongs to, for a workspace-wide list.</param>
    /// <param name="PublishAt">When the worker will publish it.</param>
    public sealed record ScheduledRow(
        Guid ScheduleId,
        Guid ItemId,
        Guid InstanceId,
        string InstanceName,
        string PluginId,
        string ContentType,
        string Slug,
        string Title,
        string Status,
        DateTimeOffset PublishAt);

    /// <summary>
    /// Everything queued to publish across the whole workspace, soonest first.
    ///
    /// <para>The scheduler has always worked and nothing has ever shown its queue. An author who
    /// scheduled a post could see "Scheduled" beside that one item, in that one collection, if
    /// they went looking — and had no way at all to answer "what is going out this week", which
    /// is the question the feature exists to serve. This is the only read in the CMS that
    /// deliberately crosses plugin instances.</para>
    ///
    /// <para>The title is read from the <b>scheduled version</b> rather than the current draft:
    /// this list says what is going to be published, and an author who has since kept writing
    /// should see the headline that is actually queued, not the one they are working on.</para>
    ///
    /// <para>Which field holds the title differs per content type, and a workspace-wide list
    /// spans several. The caller passes the mapping it read from the plugin catalogue as two
    /// parallel arrays, joined here — one query rather than one per content type, and no
    /// interpolation of a field name into SQL.</para>
    /// </summary>
    /// <param name="titleFields">
    /// <c>pluginId:contentType</c> → the field holding that type's title. A type not in the map
    /// falls back to its slug, which is also what a type with no textual field gets.
    /// </param>
    public static async Task<IReadOnlyList<ScheduledRow>> ScheduledAsync(
        DbContext db,
        Guid tenantId,
        IReadOnlyDictionary<string, string> titleFields,
        int limit,
        CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, MaxPageSize);

        const string Sql = """
            SELECT sp."Id", i."Id", pi."Id", pi."Name", pi."PluginId",
                   i."ContentType", i."Slug",
                   COALESCE(
                       NULLIF(btrim(regexp_replace(v."DataJson" ->> tf.field, '<[^>]*>', '', 'g')), ''),
                       i."Slug") AS title,
                   i."Status", sp."PublishAt"
            FROM cms.scheduled_publishes sp
            JOIN cms.content_items i ON i."Id" = sp."ItemId"
            JOIN plugins.plugin_instances pi ON pi."Id" = i."PluginInstanceId"
            LEFT JOIN cms.content_versions v ON v."Id" = sp."VersionId"
            LEFT JOIN LATERAL (
                SELECT m.field
                FROM unnest(@types, @fields) AS m(type, field)
                WHERE m.type = pi."PluginId" || ':' || i."ContentType"
                LIMIT 1
            ) tf ON TRUE
            WHERE sp."TenantId" = @tenantId
              AND sp."EnvironmentId" = @environmentId
              AND sp."Status" = 'Pending'
            ORDER BY sp."PublishAt" ASC, sp."Id" ASC
            LIMIT @take
            """;

        var parameters = new List<(string, object?)>
        {
            ("@tenantId", tenantId),
            ("@environmentId", RlsScope.EnvironmentFor(tenantId) ?? tenantId),
            ("@types", titleFields.Keys.ToArray()),
            ("@fields", titleFields.Values.ToArray()),
            ("@take", take),
        };

        return await QueryAsync(db, Sql, parameters, r => new ScheduledRow(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetGuid(2),
            r.GetString(3),
            r.GetString(4),
            r.GetString(5),
            r.GetString(6),
            r.GetString(7),
            r.GetString(8),
            r.GetFieldValue<DateTimeOffset>(9)), ct);
    }

    /// <summary>
    /// The items of one collection carrying <paramref name="tag"/>, from the DRAFT version.
    ///
    /// <para>Distinct from <see cref="TagQueries.ItemIdsWithTagAsync"/>, which reads the
    /// published version because it serves visitors. An author filtering their own list by a tag
    /// they typed this morning and have not published would otherwise get nothing back, which
    /// reads as "the filter is broken" rather than as "that tag is not live yet".</para>
    /// </summary>
    public static async Task<List<Guid>> DraftItemIdsWithTagAsync(
        DbContext db,
        Guid tenantId,
        Guid instanceId,
        string? contentType,
        string tag,
        CancellationToken ct = default)
    {
        var typeFilter = string.IsNullOrWhiteSpace(contentType)
            ? string.Empty
            : """AND i."ContentType" = @contentType""";

        var sql = $"""
            SELECT DISTINCT i."Id"
            FROM cms.content_items i
            JOIN cms.content_versions v
              ON v."Id" = COALESCE(i."CurrentDraftVersionId", i."PublishedVersionId")
            CROSS JOIN LATERAL (
                SELECT e.value AS arr
                FROM jsonb_each(v."DataJson") e
                WHERE jsonb_typeof(e.value) = 'array'
                UNION ALL
                SELECT n.value AS arr
                FROM jsonb_each(v."DataJson") e
                CROSS JOIN LATERAL jsonb_each(e.value) n
                WHERE jsonb_typeof(e.value) = 'object' AND jsonb_typeof(n.value) = 'array'
            ) entry
            CROSS JOIN LATERAL jsonb_array_elements_text(entry.arr) AS tag
            WHERE i."TenantId" = @tenantId
              AND i."PluginInstanceId" = @instanceId
              {typeFilter}
              AND lower(trim(tag.value)) = lower(trim(@tag))
            """;

        var parameters = new List<(string, object?)>
        {
            ("@tenantId", tenantId),
            ("@instanceId", instanceId),
            ("@tag", tag),
        };
        if (typeFilter.Length > 0)
        {
            parameters.Add(("@contentType", contentType));
        }

        return await QueryAsync(db, sql, parameters, r => r.GetGuid(0), ct);
    }

    /// <summary>
    /// Wildcards bound into a value are data; wildcards a user typed are not a pattern they
    /// asked for. The backslash goes first or it would escape the escapes.
    /// </summary>
    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("%", "\\%", StringComparison.Ordinal)
             .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// Runs one query and projects every row.
    ///
    /// <para>Opens the connection only if it was closed, and closes only what it opened — the
    /// same bookkeeping <see cref="TagQueries"/> does. <c>CommandBehavior.CloseConnection</c>
    /// would be shorter and wrong: this runs twice on one DbContext, and inside an EF
    /// transaction it would close a connection EF still holds.</para>
    /// </summary>
    private static async Task<List<T>> QueryAsync<T>(
        DbContext db,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<DbDataReader, T> map,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened)
        {
            // Through EF, not the raw connection: EF's open is what tells the RLS interceptor
            // (ADR 0015) the session is a new one. The tenant itself goes in front of the
            // command, below -- a raw command passes no EF interceptor.
            await db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            TenantGucInterceptor.Prepare(db, command);
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(map(reader));
            }
            return rows;
        }
        finally
        {
            if (opened)
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
