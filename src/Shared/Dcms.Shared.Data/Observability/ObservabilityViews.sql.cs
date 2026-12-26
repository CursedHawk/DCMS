namespace Dcms.Shared.Data.Observability;

/// <summary>
/// The reporting surface Grafana is allowed to see.
///
/// <para><b>Why views and not table grants.</b> Grafana always lets a dashboard editor type
/// raw SQL into a panel — there is no setting that turns that off. So "Grafana only queries
/// the right columns" cannot be a convention; it has to be a permission. These views are
/// owned by the superuser and therefore execute with its rights, which means the
/// <c>dcms_grafana</c> role needs no grant on any base table at all. It holds USAGE on
/// <c>obs</c> and SELECT on these, and a query for <c>identity."AspNetUsers"</c> from that
/// connection is a permission error rather than a data leak.</para>
///
/// <para><b>What is deliberately not here.</b> No email address, no password hash, no token,
/// no IP address, no visitor hash, no user agent, no content body. Email appears only as a
/// bucketed domain, and only because "are our users mostly on one corporate domain" is a
/// real product question that a raw address does not have to be exposed to answer. This is
/// the same default-deny stance <c>AuditRedactionDefaults</c> takes on field values, applied
/// to the reporting plane: a column is absent until someone has looked at it and decided
/// otherwise.</para>
///
/// <para><b>Partition pruning is load-bearing.</b> <c>audit.audit_events</c> is range
/// partitioned on <c>OccurredAt</c> and has no index on <c>OccurredAt</c> alone or on
/// <c>Action</c> alone — the indexes all lead with <c>TenantId</c>. A platform-wide view
/// therefore relies entirely on the planner pruning partitions by time, so every view below
/// keeps <c>OccurredAt</c> in its predicate or its GROUP BY and none of them scan the parent
/// unbounded.</para>
///
/// <para><b>MetadataJson and ChangesJson are text, not jsonb</b> (migration
/// <c>20260821115132_AuditPayloadsAsText</c> — jsonb round-tripping would change the bytes
/// and break the hash chain). Anything reading into them has to cast, which is read-only and
/// does not touch what is stored.</para>
/// </summary>
internal static class ObservabilityViews
{
    /// <summary>
    /// Bumped when a view's shape changes. Recorded in <c>obs.view_version</c> so a dashboard
    /// showing nothing can be told apart from a cluster that has not run the configurator.
    /// </summary>
    public const int Version = 7;

    /// <summary>Readable by dcms_platform only; see <see cref="PlatformAuditDetail"/>.</summary>
    public const string PlatformSchemaName = "obs_platform";

    /// <summary>
    /// Everything one audit record holds, for the platform console's record detail.
    ///
    /// <para><b>Not in <c>obs</c>.</b> Every view there is granted to dcms_grafana, and Grafana
    /// permits raw SQL — this one carries metadata and changes as written (only entity diffs
    /// pass the redactor on the way in), client addresses and user agents, for every tenant.
    /// platform-api scrubs before it answers; Grafana would not. Nor in <c>platform</c>, where
    /// dcms_platform holds DML: a plain view over audit_events is auto-updatable, and DELETE
    /// through it would reach the chain. Its own schema, SELECT for dcms_platform, nothing else.</para>
    /// </summary>
    public const string PlatformAuditDetail = $"""
        CREATE OR REPLACE VIEW {PlatformSchemaName}.v_audit_detail AS
        SELECT
            e."OccurredAt"                        AS occurred_at,
            e."TenantId"                          AS tenant_id,
            e."Action"                            AS action,
            e."Category"                          AS category,
            e."Outcome"                           AS outcome,
            e."Severity"                          AS severity,
            e."IsSandbox"                         AS is_sandbox,
            e."ActorKind"                         AS actor_kind,
            e."ActorDisplay"                      AS actor_display,
            e."ActorAttribution"                  AS actor_attribution,
            e."ResourceType"                      AS resource_type,
            e."ResourceLabel"                     AS resource_label,
            e."ServiceName"                       AS service,
            e."HttpMethod"                        AS http_method,
            e."RoutePattern"                      AS route,
            e."StatusCode"                        AS status_code,
            e."TraceId"                           AS trace_id,
            e."CorrelationId"                     AS correlation_id,
            e."Id"                                AS id,
            e."Seq"                               AS seq,
            e."EventId"                           AS event_id,
            e."RecordedAt"                        AS recorded_at,
            e."ActorId"                           AS actor_id,
            e."ActorRef"                          AS actor_ref,
            e."SubjectUserId"                     AS subject_user_id,
            e."ResourceId"                        AS resource_id,
            e."ServiceInstance"                   AS service_instance,
            e."ProducerSeq"                       AS producer_seq,
            e."CausationId"                       AS causation_id,
            e."SpanId"                            AS span_id,
            e."IpAddress"                         AS ip_address,
            e."IpTrusted"                         AS ip_trusted,
            e."UserAgent"                         AS user_agent,
            e."MetadataJson"                      AS metadata_json,
            e."ChangesJson"                       AS changes_json,
            e."RedactionVersion"                  AS redaction_version,
            e."SchemaVersion"                     AS schema_version,
            e."ChainKey"                          AS chain_key,
            e."Period"                            AS period,
            e."HashVersion"                       AS hash_version,
            encode(e."PrevHash", 'hex')           AS prev_hash,
            encode(e."Hash", 'hex')               AS hash
        FROM audit.audit_events e
        """;

    public static readonly string[] Statements =
    [
        // ------------------------------------------------------------------
        // Audit-derived: what the platform and each tenant actually did.
        // ------------------------------------------------------------------

        """
        CREATE OR REPLACE VIEW obs.v_tenant_activity_daily AS
        SELECT
            e."TenantId"                          AS tenant_id,
            COALESCE(t."Identifier", 'platform')  AS tenant_slug,
            date_trunc('day', e."OccurredAt")     AS day,
            e."Category"                          AS category,
            e."Action"                            AS action,
            e."Outcome"                           AS outcome,
            e."ServiceName"                       AS service,
            count(*)                              AS events
        FROM audit.audit_events e
        LEFT JOIN tenancy.tenants t ON t."Id" = e."TenantId"::text
        GROUP BY 1, 2, 3, 4, 5, 6, 7
        """,

        // The trace id is the whole point of this one: it is what turns a row in the audit log
        // into a link to the span tree that produced it, and it is why a user quoting a trace
        // id can be answered at all.
        // v5 briefly appended the whole record here, which put unscrubbed metadata, changes and
        // client addresses in front of dcms_grafana — and Grafana permits raw SQL. They moved to
        // obs_platform.v_audit_detail (see PlatformAuditDetail). CREATE OR REPLACE cannot drop
        // columns, so a cluster that ran v5 drops the view once; the grants below re-apply.
        """
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_schema = 'obs' AND table_name = 'v_audit_recent'
                         AND column_name = 'metadata_json') THEN
                DROP VIEW obs.v_audit_recent;
            END IF;
        END $$
        """,

        """
        CREATE OR REPLACE VIEW obs.v_audit_recent AS
        SELECT
            e."OccurredAt"                        AS occurred_at,
            e."TenantId"                          AS tenant_id,
            COALESCE(t."Identifier", 'platform')  AS tenant_slug,
            e."Action"                            AS action,
            e."Category"                          AS category,
            e."Outcome"                           AS outcome,
            e."Severity"                          AS severity,
            e."ActorKind"                         AS actor_kind,
            e."ActorDisplay"                      AS actor_display,
            e."ActorAttribution"                  AS actor_attribution,
            e."ResourceType"                      AS resource_type,
            e."ResourceLabel"                     AS resource_label,
            e."ServiceName"                       AS service,
            e."HttpMethod"                        AS http_method,
            e."RoutePattern"                      AS route,
            e."StatusCode"                        AS status_code,
            e."TraceId"                           AS trace_id,
            e."CorrelationId"                     AS correlation_id,
            e."IsSandbox"                         AS is_sandbox,
            -- APPENDED, not inserted, and that is not a style choice: CREATE OR REPLACE VIEW
            -- cannot reorder, rename or drop an existing column (42P16), so a new column added
            -- anywhere but the end turns every deploy into a DROP-and-recreate -- which also
            -- drops the grant that lets dcms_platform read this at all.
            --
            -- Both exist for the platform console's audit page, which reads this view directly
            -- rather than asking admin-api: the id is what a row links to, and the pair
            -- (occurred_at, seq) is the keyset cursor. Ordering on occurred_at alone would skip
            -- or repeat rows whenever two records share a timestamp, which they routinely do --
            -- a request and the record of its own denial are written in the same tick.
            e."Id"                                AS id,
            e."Seq"                               AS seq
        FROM audit.audit_events e
        LEFT JOIN tenancy.tenants t ON t."Id" = e."TenantId"::text
        """,

        // Integrity, from the anchors rather than from the rows. A month whose partition has
        // been dropped by retention still shows here as sealed — that is what an anchor is for,
        // and a gap in the months is meant to be visible as a gap rather than as an absence.
        """
        CREATE OR REPLACE VIEW obs.v_audit_integrity AS
        SELECT
            a."ChainKey"                          AS chain_key,
            COALESCE(t."Identifier", 'platform')  AS tenant_slug,
            a."Period"                            AS period,
            a."FirstSeq"                          AS first_seq,
            a."LastSeq"                           AS last_seq,
            a."RowCount"                          AS row_count,
            a."SealedAt"                          AS sealed_at,
            a."PartitionDroppedAt"                AS partition_dropped_at,
            (a."PartitionDroppedAt" IS NOT NULL)  AS rows_dropped
        FROM audit.chain_anchors a
        LEFT JOIN tenancy.tenants t ON t."Id" = a."ChainKey"::text
        """,

        // ------------------------------------------------------------------
        // Users and growth.
        // ------------------------------------------------------------------

        """
        CREATE OR REPLACE VIEW obs.v_users_summary AS
        SELECT
            date_trunc('day', u."CreatedAt")                         AS day,
            count(*)                                                 AS signups,
            count(*) FILTER (WHERE u."EmailConfirmed")               AS confirmed,
            count(*) FILTER (WHERE u."ForgejoUsername" IS NOT NULL)  AS git_enabled,
            count(*) FILTER (WHERE u."LockoutEnd" > now())           AS locked_out
        FROM identity."AspNetUsers" u
        GROUP BY 1
        """,

        // There is no LastLoginAt column anywhere in the schema, and there is not going to be
        // one: the audit log already records every sign-in with a SubjectUserId, so a second
        // copy on the user row would be a denormalisation that can disagree with the record of
        // record. This view is the login history, derived from the thing that has it.
        """
        CREATE OR REPLACE VIEW obs.v_user_activity AS
        SELECT
            u."Id"                                                    AS user_id,
            u."DisplayName"                                           AS display_name,
            u."CreatedAt"                                             AS created_at,
            u."EmailConfirmed"                                        AS email_confirmed,
            l.last_login_at,
            l.logins_30d,
            l.failed_30d,
            m.tenant_count
        FROM identity."AspNetUsers" u
        LEFT JOIN LATERAL (
            SELECT
                max(e."OccurredAt") FILTER (WHERE e."Action" = 'auth.login.succeeded') AS last_login_at,
                count(*) FILTER (WHERE e."Action" = 'auth.login.succeeded')            AS logins_30d,
                count(*) FILTER (WHERE e."Action" = 'auth.login.failed')               AS failed_30d
            FROM audit.audit_events e
            WHERE e."SubjectUserId" = u."Id"
              AND e."OccurredAt" >= now() - interval '30 days'
        ) l ON TRUE
        LEFT JOIN LATERAL (
            SELECT count(*) AS tenant_count
            FROM tenancy.tenant_memberships tm
            WHERE tm."UserId" = u."Id"
        ) m ON TRUE
        """,

        // Demographics of platform users, as far as the data honestly goes.
        //
        // There is no country and no locale on a user row — the only country on this platform
        // is analytics.events.Country, which is a site visitor's, not an operator's, and is
        // derived from a caller-asserted header at that. So this reports what is actually
        // known: when they joined, how they authenticate, and a bucketed email domain. Inventing
        // a geography from an IP would be a worse answer than not having one.
        """
        CREATE OR REPLACE VIEW obs.v_user_demographics AS
        SELECT
            date_trunc('month', u."CreatedAt")                        AS signup_month,
            CASE
                WHEN g."UserId" IS NOT NULL THEN 'google'
                WHEN u."PasswordHash" IS NOT NULL THEN 'password'
                ELSE 'unknown'
            END                                                       AS auth_method,
            CASE
                WHEN u."NormalizedEmail" IS NULL THEN 'unknown'
                ELSE lower(split_part(u."NormalizedEmail", '@', 2))
            END                                                       AS email_domain,
            u."EmailConfirmed"                                        AS email_confirmed,
            count(*)                                                  AS users
        FROM identity."AspNetUsers" u
        LEFT JOIN LATERAL (
            SELECT ul."UserId" FROM identity."AspNetUserLogins" ul
            WHERE ul."UserId" = u."Id" LIMIT 1
        ) g ON TRUE
        GROUP BY 1, 2, 3, 4
        """,

        """
        CREATE OR REPLACE VIEW obs.v_growth_daily AS
        SELECT
            d.day,
            (SELECT count(*) FROM tenancy.tenants x        WHERE date_trunc('day', x."CreatedAt") = d.day) AS new_tenants,
            (SELECT count(*) FROM identity."AspNetUsers" x WHERE date_trunc('day', x."CreatedAt") = d.day) AS new_users,
            (SELECT count(*) FROM sites.sites x            WHERE date_trunc('day', x."CreatedAt") = d.day) AS new_sites,
            (SELECT count(*) FROM cms.content_items x      WHERE date_trunc('day', x."CreatedAt") = d.day) AS new_content
        FROM (
            SELECT generate_series(
                date_trunc('day', now() - interval '365 days'),
                date_trunc('day', now()),
                interval '1 day') AS day
        ) d
        """,

        // ------------------------------------------------------------------
        // Tenants: what each one has and how much of it.
        // ------------------------------------------------------------------

        """
        CREATE OR REPLACE VIEW obs.v_tenant_inventory AS
        SELECT
            t."Id"::uuid                                                                       AS tenant_id,
            t."Identifier"                                                                     AS tenant_slug,
            t."Name"                                                                           AS tenant_name,
            t."Status"                                                                         AS status,
            t."CreatedAt"                                                                      AS created_at,
            (SELECT count(*) FROM tenancy.tenant_memberships x WHERE x."TenantId" = t."Id"::uuid) AS members,
            (SELECT count(*) FROM tenancy.domains x            WHERE x."TenantId" = t."Id"::uuid) AS domains,
            (SELECT count(*) FROM tenancy.domains x            WHERE x."TenantId" = t."Id"::uuid AND x."VerifiedAt" IS NOT NULL) AS verified_domains,
            (SELECT count(*) FROM sites.sites x                WHERE x."TenantId" = t."Id"::uuid) AS sites,
            (SELECT count(*) FROM cms.content_items x          WHERE x."TenantId" = t."Id"::uuid) AS content_items,
            (SELECT count(*) FROM cms.content_items x          WHERE x."TenantId" = t."Id"::uuid AND x."PublishedVersionId" IS NOT NULL) AS published_items,
            (SELECT count(*) FROM media.media_assets x         WHERE x."TenantId" = t."Id"::uuid) AS media_assets,
            (SELECT count(*) FROM plugins.plugin_instances x   WHERE x."TenantId" = t."Id"::uuid AND x."Enabled") AS enabled_plugins,
            (SELECT count(*) FROM visitors.visitor_accounts x  WHERE x."TenantId" = t."Id"::uuid) AS visitor_accounts,
            (SELECT count(*) FROM forms.form_submissions x     WHERE x."TenantId" = t."Id"::uuid) AS form_submissions,
            -- Last: CREATE OR REPLACE VIEW only appends columns. ADR 0028: environments are a
            -- dimension of the tenant (the conversion dropped the view ADR 0026's columns fed), so
            -- each row is a workspace, with its environments besides production.
            t."Id"::uuid                                                                       AS workspace_id,
            (SELECT string_agg(e."Name", ', ' ORDER BY e."Order") FROM tenancy.environments e
             WHERE e."TenantId" = t."Id"::uuid AND e."Id" <> e."TenantId")                     AS environment,
            -- APPENDED (ADR 0043): a deleted workspace waiting out its grace period.
            t."DeletionScheduledAt"                                                            AS deletion_scheduled_at
        FROM tenancy.tenants t
        """,

        // Originals and variants counted separately, because "why is this tenant using 4 GB"
        // is usually answered by the variant ladder rather than by what anyone uploaded.
        """
        CREATE OR REPLACE VIEW obs.v_storage_usage AS
        SELECT
            t."Id"::uuid                                              AS tenant_id,
            t."Identifier"                                            AS tenant_slug,
            COALESCE(a.original_bytes, 0)                             AS original_bytes,
            COALESCE(v.variant_bytes, 0)                              AS variant_bytes,
            COALESCE(a.original_bytes, 0) + COALESCE(v.variant_bytes, 0) AS total_bytes,
            COALESCE(a.asset_count, 0)                                AS asset_count,
            -- APPENDED (see v_audit_recent): the cap total_bytes is measured against.
            t."StorageQuotaBytes"                                     AS quota_bytes
        FROM tenancy.tenants t
        LEFT JOIN LATERAL (
            -- An original the tenant deleted (keeping its web copies) no longer takes space.
            SELECT sum(x."SizeBytes") FILTER (WHERE x."OriginalDeletedAt" IS NULL) AS original_bytes,
                   count(*) AS asset_count
            FROM media.media_assets x WHERE x."TenantId" = t."Id"::uuid
        ) a ON TRUE
        LEFT JOIN LATERAL (
            SELECT sum(x."SizeBytes") AS variant_bytes
            FROM media.media_variants x WHERE x."TenantId" = t."Id"::uuid
        ) v ON TRUE
        """,

        """
        CREATE OR REPLACE VIEW obs.v_site_builds AS
        SELECT
            b."CreatedAt"                         AS created_at,
            b."CompletedAt"                       AS completed_at,
            b."TenantId"                          AS tenant_id,
            COALESCE(t."Identifier", 'unknown')   AS tenant_slug,
            s."Name"                              AS site_name,
            s."RenderMode"                        AS render_mode,
            b."Status"                            AS status,
            b."GitCommitSha" IS NOT NULL          AS from_git,
            EXTRACT(EPOCH FROM (b."CompletedAt" - b."CreatedAt")) AS duration_seconds
        FROM sites.site_builds b
        LEFT JOIN sites.sites s   ON s."Id" = b."SiteId"
        LEFT JOIN tenancy.tenants t ON t."Id" = b."TenantId"::text
        """,

        // ------------------------------------------------------------------
        // Site visitors. The one place real demographics exist.
        // ------------------------------------------------------------------

        // Country here is derived from a request header at ingest (HeaderGeoIpResolver) and
        // there is no edge in front of this platform that stamps one — no Cloudflare, no
        // proxy — so it is caller-asserted and largely null. Reported because it is what the
        // schema has; label it as asserted wherever it is shown.
        """
        CREATE OR REPLACE VIEW obs.v_visitor_demographics AS
        SELECT
            e."TenantId"                          AS tenant_id,
            COALESCE(t."Identifier", 'unknown')   AS tenant_slug,
            date_trunc('day', e."OccurredAt")     AS day,
            COALESCE(e."Country", 'unknown')      AS country,
            COALESCE(e."Device", 'unknown')       AS device,
            COALESCE(e."Browser", 'unknown')      AS browser,
            COALESCE(e."Os", 'unknown')           AS os,
            COALESCE(e."UtmSource", 'direct')     AS utm_source,
            COALESCE(e."UtmMedium", 'none')       AS utm_medium,
            COALESCE(e."UtmCampaign", 'none')     AS utm_campaign,
            count(*)                              AS events,
            count(DISTINCT e."VisitorHash")       AS visitors,
            count(DISTINCT e."SessionId")         AS sessions
        FROM analytics.events e
        LEFT JOIN tenancy.tenants t ON t."Id" = e."TenantId"::text
        WHERE e."OccurredAt" >= now() - interval '90 days'
        GROUP BY 1, 2, 3, 4, 5, 6, 7, 8, 9, 10
        """,

        // Reads the pre-aggregated rollups rather than raw events, which is the whole reason
        // daily_rollups exists. Raw events are subject to the 90-day retention added alongside
        // this work; the rollups are kept indefinitely, so this is also the only view that
        // still answers questions about last year.
        """
        CREATE OR REPLACE VIEW obs.v_visitor_traffic_daily AS
        SELECT
            r."TenantId"                          AS tenant_id,
            COALESCE(t."Identifier", 'unknown')   AS tenant_slug,
            r."Day"                               AS day,
            r."Type"                              AS event_type,
            r."Path"                              AS path,
            r."Count"                             AS events
        FROM analytics.daily_rollups r
        LEFT JOIN tenancy.tenants t ON t."Id" = r."TenantId"::text
        """,

        // The latest usage snapshot per tenant (admin-api's TenantUsageMeasurer): every
        // category a tenant stores, as the consoles show it. Item labels are site and plugin
        // names, nothing more personal.
        """
        CREATE OR REPLACE VIEW obs.v_tenant_usage AS
        SELECT
            u."TenantId"    AS tenant_id,
            t."Identifier"  AS tenant_slug,
            u."MeasuredAt"  AS measured_at,
            u."TotalBytes"  AS total_bytes,
            u."Categories"  AS categories
        FROM tenancy.tenant_usage u
        JOIN tenancy.tenants t ON t."Id" = u."TenantId"::text
        """,

        // ------------------------------------------------------------------
        // The platform's newer features (v7). Counts, states and durations only: a job's error
        // detail, a function's input and logs, a task's text and a message's body are a tenant's
        // data, and stay out for the reason at the top of this file.
        // ------------------------------------------------------------------

        """
        CREATE OR REPLACE VIEW obs.v_jobs AS
        SELECT
            j."CreatedAt"                                             AS created_at,
            j."StartedAt"                                             AS started_at,
            j."FinishedAt"                                            AS finished_at,
            COALESCE(t."Identifier", 'platform')                      AS tenant_slug,
            j."Kind"                                                  AS kind,
            j."Lane"                                                  AS lane,
            (ARRAY['queued','running','succeeded','failed','canceled'])[j."Status" + 1] AS status,
            j."Attempts"                                              AS attempts,
            j."ErrorKey"                                              AS error_key,
            j."Routine"                                               AS routine,
            EXTRACT(EPOCH FROM (COALESCE(j."StartedAt", now()) - j."CreatedAt"))  AS wait_seconds,
            EXTRACT(EPOCH FROM (j."FinishedAt" - j."StartedAt"))      AS run_seconds
        FROM jobs.jobs j
        LEFT JOIN tenancy.tenants t ON t."Id" = j."TenantId"::text
        """,

        """
        CREATE OR REPLACE VIEW obs.v_function_runs AS
        SELECT
            r."CreatedAt"                                             AS created_at,
            COALESCE(t."Identifier", 'unknown')                       AS tenant_slug,
            COALESCE(e."Name", 'production')                          AS environment,
            r."Function"                                              AS function,
            r."TriggerKind"                                           AS trigger_kind,
            r."Status"                                                AS status,
            r."Attempts"                                              AS attempts,
            r."Calls"                                                 AS calls,
            r."DurationMs"                                            AS duration_ms
        FROM functions.runs r
        LEFT JOIN tenancy.tenants t ON t."Id" = r."TenantId"::text
        LEFT JOIN tenancy.environments e ON e."Id" = r."EnvironmentId"
        """,

        // The ledger both consoles bill from. No user id: whose key paid is `source`.
        """
        CREATE OR REPLACE VIEW obs.v_ai_usage AS
        SELECT
            u."Day"                                                   AS day,
            COALESCE(t."Identifier", 'unknown')                       AS tenant_slug,
            u."Source"                                                AS source,
            u."ProviderKind"                                          AS provider_kind,
            u."Model"                                                 AS model,
            u."Calls"                                                 AS calls,
            u."InputTokens"                                           AS input_tokens,
            u."OutputTokens"                                          AS output_tokens,
            u."CacheReadTokens"                                       AS cache_read_tokens,
            u."CacheWriteTokens"                                      AS cache_write_tokens
        FROM ai.usage u
        LEFT JOIN tenancy.tenants t ON t."Id" = u."TenantId"::text
        """,

        """
        CREATE OR REPLACE VIEW obs.v_site_audits AS
        SELECT
            a."CreatedAt"                                             AS created_at,
            COALESCE(t."Identifier", 'unknown')                       AS tenant_slug,
            s."Name"                                                  AS site_name,
            a."Target"                                                AS target,
            a."Status"                                                AS status,
            (a."MobileJson"  -> 'scores' ->> 'performance')::int      AS mobile_performance,
            (a."DesktopJson" -> 'scores' ->> 'performance')::int      AS desktop_performance,
            (a."MobileJson"  -> 'scores' ->> 'accessibility')::int    AS accessibility,
            (a."MobileJson"  -> 'scores' ->> 'seo')::int              AS seo
        FROM sites.site_audits a
        LEFT JOIN sites.sites s ON s."Id" = a."SiteId"
        LEFT JOIN tenancy.tenants t ON t."Id" = a."TenantId"::text
        """,

        """
        CREATE OR REPLACE VIEW obs.v_certificates AS
        SELECT
            c."Hostname"                                              AS hostname,
            c."Issuer"                                                AS issuer,
            CASE c."Source" WHEN 0 THEN 'automatic' ELSE 'uploaded' END AS source,
            -- A host that has only ever failed has a row whose expiry is -infinity.
            NULLIF(c."NotAfter", '-infinity')                         AS not_after,
            EXTRACT(EPOCH FROM (NULLIF(c."NotAfter", '-infinity') - now())) / 86400 AS days_left,
            c."RenewedAt"                                             AS renewed_at,
            c."ConsecutiveFailures"                                   AS consecutive_failures
        FROM edge.certificates c
        """,

        // What is waiting to leave the database. A dispatcher that stopped shows here as an age
        // that only grows, whichever service it runs in.
        """
        CREATE OR REPLACE VIEW obs.v_outboxes AS
        SELECT 'content' AS outbox, count(*) AS pending,
               COALESCE(EXTRACT(EPOCH FROM (now() - min("OccurredAt"))), 0) AS oldest_seconds
        FROM cms.content_outbox WHERE "SentAt" IS NULL
        UNION ALL
        SELECT 'dynamic apps', count(*), COALESCE(EXTRACT(EPOCH FROM (now() - min("OccurredAt"))), 0)
        FROM apps.outbox WHERE "SentAt" IS NULL
        UNION ALL
        SELECT 'audit', count(*), COALESCE(EXTRACT(EPOCH FROM (now() - min("OccurredAt"))), 0)
        FROM audit.audit_outbox WHERE "AppliedAt" IS NULL
        """,

        """
        CREATE OR REPLACE VIEW obs.v_plugin_adoption AS
        SELECT
            p."PluginId"                                              AS plugin,
            p."PluginVersion"                                         AS version,
            count(*)                                                  AS instances,
            count(*) FILTER (WHERE p."Enabled")                       AS enabled,
            count(DISTINCT p."TenantId")                              AS tenants
        FROM plugins.plugin_instances p
        GROUP BY 1, 2
        """,

        // Dynamic Apps records are not counted here: that table is hundreds of thousands of rows
        // with no index on time alone. v_tenant_usage carries their number.
        """
        CREATE OR REPLACE VIEW obs.v_feature_activity_daily AS
        SELECT COALESCE(t."Identifier", 'platform') AS tenant_slug, x.day, x.feature, x.events
        FROM (
            SELECT "TenantId", date_trunc('day', "SentAt") AS day, 'live chat messages' AS feature, count(*) AS events
            FROM chat.messages WHERE "SentAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'live chat conversations', count(*)
            FROM chat.conversations WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'community messages', count(*)
            FROM community.messages WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "SubmittedAt"), 'form submissions', count(*)
            FROM forms.form_submissions WHERE "SubmittedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'visitor sign-ups', count(*)
            FROM visitors.visitor_accounts WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'media uploads', count(*)
            FROM media.media_assets WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'notifications', count(*)
            FROM notifications.notifications WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'AI conversations', count(*)
            FROM ai.conversations WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'function deployments', count(*)
            FROM functions.deployments WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
            UNION ALL
            SELECT "TenantId", date_trunc('day', "CreatedAt"), 'solution versions', count(*)
            FROM tenancy.solution_versions WHERE "CreatedAt" >= now() - interval '180 days' GROUP BY 1, 2
        ) x
        LEFT JOIN tenancy.tenants t ON t."Id" = x."TenantId"::text
        """,

        """
        CREATE OR REPLACE VIEW obs.v_feature_inventory AS
        SELECT
            t."Identifier"                                                                         AS tenant_slug,
            (SELECT count(*) FROM tenancy.environments x WHERE x."TenantId" = t."Id"::uuid)        AS environments,
            (SELECT count(*) FROM tenancy.environment_lanes x WHERE x."TenantId" = t."Id"::uuid)   AS lanes,
            (SELECT count(*) FROM tenancy.solutions x WHERE x."TenantId" = t."Id"::uuid)           AS solutions,
            (SELECT count(*) FROM apps.apps x WHERE x."TenantId" = t."Id"::uuid)                   AS dynamic_apps,
            (SELECT COALESCE(sum((i ->> 'rows')::bigint), 0)
             FROM tenancy.tenant_usage u, jsonb_array_elements(u."Categories") c, jsonb_array_elements(c -> 'items') i
             WHERE u."TenantId" = t."Id"::uuid AND c ->> 'key' = 'dynamicApps' AND i ->> 'key' = 'records') AS app_records,
            (SELECT count(DISTINCT x."InstanceId") FROM functions.deployments x WHERE x."TenantId" = t."Id"::uuid) AS function_apps,
            (SELECT count(*) FROM community.channels x WHERE x."TenantId" = t."Id"::uuid)          AS community_channels,
            (SELECT count(*) FROM tenancy.agent_tokens x WHERE x."TenantId" = t."Id"::uuid
              AND x."RevokedAt" IS NULL AND (x."ExpiresAt" IS NULL OR x."ExpiresAt" > now()))      AS agent_tokens
        FROM tenancy.tenants t
        """,

        // Accounts of tenants' own sign-in realms (the User Authentication plugin).
        """
        CREATE OR REPLACE VIEW obs.v_realm_users AS
        SELECT
            COALESCE(t."Identifier", 'unknown')                                          AS tenant_slug,
            u."Status"                                                                   AS status,
            count(*)                                                                     AS users,
            count(*) FILTER (WHERE u."LastSignInAt" >= now() - interval '30 days')       AS active_30d,
            count(*) FILTER (WHERE u."LockoutEnd" > now())                               AS locked_out
        FROM identity.realm_users u
        LEFT JOIN tenancy.tenants t ON t."Id" = u."TenantId"::text
        GROUP BY 1, 2
        """,

        // ------------------------------------------------------------------
        // Marker.
        // ------------------------------------------------------------------

        // An empty dashboard has two causes that look identical: nothing happened, or the
        // views were never created on this cluster. This tells them apart.
        $"""
        CREATE OR REPLACE VIEW obs.view_version AS
        SELECT {Version} AS version, now() AS checked_at
        """,
    ];
}
