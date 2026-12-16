using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.PluginSdk.Runtime;

/// <summary>
/// Assembles the per-tenant OpenAPI document from the enabled plugin instances'
/// fragments. Built directly as a JSON object (OpenAPI 3.1) to avoid coupling to
/// a specific OpenAPI object-model library. Paths are mounted under
/// /api/{instanceSlug}; tags and component schemas are namespaced per instance.
/// </summary>
public sealed class OpenApiAssembler(PluginRegistry registry, Versions.PluginVersionHost? versions = null)
{
    /// <summary>The build describing <paramref name="instance"/> (ADR 0047), with the services it resolves from; null when it is unavailable.</summary>
    private (IPlugin Plugin, IServiceProvider? Services)? BuildOf(PluginInstanceContext instance, IServiceProvider? services)
    {
        if (versions is null || versions.RunsCurrent(instance))
        {
            return registry.FindPlugin(instance.PluginId) is { } current ? (current, services) : null;
        }
        try
        {
            var runtime = versions.For(instance);
            return (runtime.Plugin, services?.GetService<Versions.PluginVersionScopes>()?.For(runtime) ?? services);
        }
        catch (Versions.PluginVersionUnavailableException)
        {
            return null;
        }
    }

    private const string Preamble =
        "Auto-generated content API for this tenant. Each tag is a configured plugin instance; " +
        "its description states what that instance is for. List endpoints return " +
        "{ items, page, pageSize, totalCount } and accept ?page & ?pageSize. Media fields hold asset " +
        "ids served at /api/media/{assetId}/{variant} (images: webp-320..1920, thumb; video: hls-master).";

    /// <param name="serverUrls">
    /// Base URLs to advertise as OpenAPI <c>servers</c> (e.g. the tenant's verified
    /// domains), so a docs "try it" call targets a real host. When null/empty the
    /// spec uses a relative <c>"/"</c> server (correct when served from that host).
    /// </param>
    /// <param name="tagging">
    /// Whether this tenant actually publishes tags. When it does, the document
    /// gains the tag index and a <c>?tag=</c> filter on every list; when it does
    /// not, neither appears — a documented endpoint that answers with an empty
    /// list on every site that has never used a tag is noise in every one of
    /// those tenants' API docs, and the reason this is a parameter rather than
    /// something always emitted.
    /// </param>
    public JsonObject Build(
        string tenantName,
        IReadOnlyList<PluginInstanceContext> instances,
        IReadOnlyList<string>? serverUrls = null,
        bool tagging = false)
        => Build(tenantName, instances, (plugin, instance) => plugin.BuildOpenApiFragment(instance), serverUrls, tagging);

    /// <summary>
    /// As <see cref="Build(string, IReadOnlyList{PluginInstanceContext}, IReadOnlyList{string}?, bool)"/>,
    /// through each plugin's <see cref="IPlugin.BuildOpenApiFragmentAsync"/>: what the hosts
    /// serve, so a plugin whose API is runtime data is described as it is now.
    /// </summary>
    public async Task<JsonObject> BuildAsync(
        string tenantName,
        IReadOnlyList<PluginInstanceContext> instances,
        IServiceProvider services,
        IReadOnlyList<string>? serverUrls = null,
        bool tagging = false,
        CancellationToken ct = default)
    {
        var fragments = new Dictionary<Guid, OpenApiFragment>();
        foreach (var instance in instances)
        {
            if (BuildOf(instance, services) is var (plugin, own))
            {
                fragments[instance.InstanceId] = await plugin.BuildOpenApiFragmentAsync(instance, own!, ct);
            }
        }
        return Build(tenantName, instances.Where(i => fragments.ContainsKey(i.InstanceId)).ToList(),
            (_, instance) => fragments[instance.InstanceId], serverUrls, tagging);
    }

    /// <summary>
    /// The instances' API versions beyond their config (<see cref="IPlugin.ApiVersionAsync"/>), as
    /// one string for a cache key; empty when no plugin has one.
    /// </summary>
    public async Task<string> ApiVersionsAsync(IReadOnlyList<PluginInstanceContext> instances, IServiceProvider services, CancellationToken ct)
    {
        var versions = new List<string>();
        foreach (var instance in instances.OrderBy(i => i.Slug, StringComparer.Ordinal))
        {
            if (BuildOf(instance, services) is var (plugin, own) && await plugin.ApiVersionAsync(instance, own!, ct) is { } version)
            {
                versions.Add($"{instance.Slug}={version}");
            }
        }
        return string.Join(",", versions);
    }

    private JsonObject Build(
        string tenantName,
        IReadOnlyList<PluginInstanceContext> instances,
        Func<IPlugin, PluginInstanceContext, OpenApiFragment> fragmentOf,
        IReadOnlyList<string>? serverUrls,
        bool tagging)
    {
        var paths = new JsonObject();
        var tags = new JsonArray();
        var schemas = new JsonObject();
        var realtime = new JsonObject();

        foreach (var instance in instances.OrderBy(i => i.Slug, StringComparer.Ordinal))
        {
            if (BuildOf(instance, null) is not var (plugin, _))
            {
                continue;
            }

            var fragment = fragmentOf(plugin, instance);
            // A plugin without a fragment of its own (OpenApiFragment.Empty) is tagged by the instance.
            var (tag, tagDescription) = fragment.TagName.Length > 0 ? (fragment.TagName, fragment.TagDescription) : (instance.Name, instance.Description);

            foreach (var path in fragment.Paths)
            {
                var fullPath = $"/api/{instance.Slug}{path.RelativePath}";
                var pathItem = paths[fullPath] as JsonObject ?? [];
                pathItem[path.Method] = BuildOperation(tag, path, tagging && IsListOperation(path, fragment.Schemas));
                paths[fullPath] = pathItem;
            }

            foreach (var (name, schema) in fragment.Schemas)
            {
                schemas[name] = schema.DeepClone();
            }
            if (fragment.Realtime is { } surface)
            {
                realtime[instance.Slug] = surface.DeepClone();
            }

            // Only an instance with operations gets a tag: one without (Search, Google Analytics) would
            // leave an empty or unused tag in the document.
            if (AddContractOperations(plugin, instance, tag, paths) || fragment.Paths.Count > 0 || fragment.Realtime is not null)
            {
                tags.Add(new JsonObject { ["name"] = tag, ["description"] = tagDescription });
            }
        }

        if (tagging)
        {
            tags.Add(new JsonObject
            {
                ["name"] = TagIndexTag,
                ["description"] =
                    "Tags this tenant's published content carries. Tags are the one piece of " +
                    "structure that crosses collections — the same tag can sit on an event, a " +
                    "gallery and a post — so they are indexed here rather than per plugin.",
            });
            paths["/api/tags"] = new JsonObject { ["get"] = TagIndexOperation() };
        }

        var servers = new JsonArray();
        if (serverUrls is { Count: > 0 })
        {
            foreach (var url in serverUrls)
            {
                servers.Add(new JsonObject { ["url"] = url });
            }
        }
        else
        {
            servers.Add(new JsonObject { ["url"] = "/" });
        }

        var document = new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = $"{tenantName} Content API",
                ["version"] = "1.0.0",
                ["description"] = Preamble,
            },
            ["servers"] = servers,
            ["tags"] = tags,
            ["paths"] = paths,
            ["components"] = new JsonObject { ["schemas"] = schemas },
        };
        if (realtime.Count > 0)
        {
            // OpenAPI has no WebSocket operations; the realtime channels sit beside them (ADR 0037).
            document["x-dcms-realtime"] = realtime;
        }
        return document;
    }

    /// <summary>
    /// The instance's site-exposed contract operations, at
    /// <c>/api/{slug}/_contracts/{contractId}/{operation}</c> (served by the contract dispatcher),
    /// so a site's generated client can call them like any other route of the instance.
    /// </summary>
    /// <returns>Whether the instance exposes any.</returns>
    private bool AddContractOperations(IPlugin plugin, PluginInstanceContext instance, string tag, JsonObject paths)
    {
        var contracts = (plugin.Manifest.Provides ?? [])
            .Select(p => registry.FindContract(p.Contract)?.Descriptor)
            .OfType<ContractDescriptor>()
            .ToList();
        var added = false;
        foreach (var contract in contracts)
        {
            foreach (var op in contract.Operations.Where(o => o.Expose.HasFlag(OpExposure.Site)))
            {
                var operation = new JsonObject
                {
                    ["tags"] = new JsonArray { tag },
                    ["operationId"] = $"{instance.Slug}_{contract.Name.Replace('.', '_').Replace('-', '_')}_{op.Name}",
                    ["summary"] = op.Description ?? $"{contract.Id} {op.Name}",
                    ["description"] = $"{instance.Description}\n\n{op.Description}\n\nContract: {contract.Id} ({contract.Description})",
                    // api.{slug}.{contract short name}.{operation}: visitors.identity@1 GetCurrent
                    // on "members" becomes api.members.identity.getCurrent().
                    ["x-dcms-client"] = new JsonArray(ClientName(contract.Name), ClientName(op.Name)),
                    ["x-dcms-contract"] = contract.Id,
                };
                if (op.InputType is not null)
                {
                    operation["requestBody"] = new JsonObject
                    {
                        ["required"] = true,
                        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = op.InputSchema.DeepClone() } },
                    };
                }
                var response = new JsonObject { ["description"] = "Success" };
                if (op.OutputSchema is { } output)
                {
                    response["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = output.DeepClone() } };
                }
                operation["responses"] = new JsonObject { [op.OutputSchema is null ? "204" : "200"] = response };
                paths[$"/api/{instance.Slug}/_contracts/{contract.Id}/{op.Name}"] = new JsonObject { ["post"] = operation };
                added = true;
            }
        }
        return added;
    }

    /// <summary>The last dotted segment of a name, camel-cased: "visitors.identity" → "identity", "GetCurrent" → "getCurrent".</summary>
    private static string ClientName(string name)
    {
        var last = name.Split('.')[^1];
        var parts = last.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var joined = string.Concat(parts.Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
        return char.ToLowerInvariant(joined[0]) + joined[1..];
    }

    /// <summary>The OpenAPI tag the cross-collection tag index is grouped under.</summary>
    private const string TagIndexTag = "Tags";

    /// <summary>
    /// A list operation is a GET whose path names no single item and whose response is a paged
    /// list. That is the only shape `?tag=` means anything on — filtering a fetch-by-slug would be
    /// a parameter that can only ever return the item or nothing.
    ///
    /// <para>The response half matters: without it, any parameterless GET qualified, so Branding's
    /// single public object was documented — and its generated client typed — as accepting a tag
    /// filter it ignores.</para>
    /// </summary>
    private static bool IsListOperation(OpenApiPathFragment path, IReadOnlyDictionary<string, JsonNode> schemas)
    {
        if (!string.Equals(path.Method, "get", StringComparison.OrdinalIgnoreCase) || path.RelativePath.Contains('{'))
        {
            return false;
        }
        var response = path.ResponseSchema;
        if (response?["$ref"] is JsonValue reference
            && schemas.TryGetValue(reference.GetValue<string>().Split('/')[^1], out var resolved))
        {
            response = resolved;
        }
        return response?["properties"] is JsonObject props && props["items"] is not null && props["totalCount"] is not null;
    }

    /// <param name="listFilter">Whether this operation takes the tag filter — see <see cref="IsListOperation"/>.</param>
    private static JsonObject BuildOperation(string tag, OpenApiPathFragment path, bool listFilter)
    {
        var operation = new JsonObject
        {
            ["tags"] = new JsonArray { tag },
            ["operationId"] = path.OperationId,
            ["summary"] = path.Summary,
            ["description"] = path.Description,
        };

        if (path.ClientPath is { Count: > 0 } clientPath)
        {
            operation["x-dcms-client"] = new JsonArray(clientPath.Select(s => (JsonNode)s).ToArray());
        }
        foreach (var (key, value) in path.Extensions ?? new Dictionary<string, JsonNode>())
        {
            if (key.StartsWith("x-", StringComparison.Ordinal))
            {
                operation[key] = value.DeepClone();
            }
        }

        var parameters = new JsonArray();
        if (path.Parameters is { Count: > 0 })
        {
            foreach (var parameter in path.Parameters)
            {
                parameters.Add(parameter.DeepClone());
            }
        }
        if (listFilter)
        {
            parameters.Add(QueryParameter(
                "tag",
                "Return only items carrying this tag. Matched case-insensitively across " +
                "every tag field of the item. See GET /api/tags for what this tenant uses."));
            parameters.Add(QueryParameter(
                "tagField",
                "Restrict the tag match to one field, for content types that carry more " +
                "than one tag list (an event has genres as well as tags). Optional; " +
                "omitted means any field."));
        }
        if (parameters.Count > 0)
        {
            operation["parameters"] = parameters;
        }

        if (path.RequestBodySchema is { } requestSchema)
        {
            operation["requestBody"] = new JsonObject
            {
                ["required"] = true,
                ["content"] = new JsonObject
                {
                    ["application/json"] = new JsonObject { ["schema"] = requestSchema.DeepClone() },
                },
            };
        }

        // The success response carries a JSON body only when a schema is supplied
        // (reads); write beacons like analytics collect return an empty 202.
        var response = new JsonObject { ["description"] = "Success" };
        if (path.ResponseSchema is { } responseSchema)
        {
            response["content"] = new JsonObject
            {
                ["application/json"] = new JsonObject { ["schema"] = responseSchema.DeepClone() },
            };
        }
        operation["responses"] = new JsonObject { [path.SuccessStatus] = response };

        return operation;
    }

    private static JsonObject QueryParameter(string name, string description) => new()
    {
        ["name"] = name,
        ["in"] = "query",
        ["required"] = false,
        ["description"] = description,
        ["schema"] = new JsonObject { ["type"] = "string" },
    };

    /// <summary>
    /// `GET /api/tags`, described in full — the point of the index is that a site
    /// can be built against it without reading this service's source, so each
    /// occurrence carries the call that fetches it.
    /// </summary>
    private static JsonObject TagIndexOperation() => new()
    {
        ["tags"] = new JsonArray { TagIndexTag },
        ["operationId"] = "listTags",
        ["summary"] = "Tags in use, and where",
        ["description"] =
            "Every tag this tenant's published content carries, most used first, each with the " +
            "collections and fields it appears in and a ready-made delivery call for that " +
            "combination. Tags differing only in case are grouped and reported under the " +
            "spelling used most. Drafts are excluded — an unpublished tag is as unpublished as " +
            "the item carrying it.",
        ["parameters"] = new JsonArray
        {
            QueryParameter("contentType", "Only tags used by this content type."),
            QueryParameter("field", "Only tags coming from this field (e.g. `genres`)."),
        },
        ["responses"] = new JsonObject
        {
            ["200"] = new JsonObject
            {
                ["description"] = "The tag index",
                ["content"] = new JsonObject
                {
                    ["application/json"] = new JsonObject { ["schema"] = TagIndexSchema() },
                },
            },
        },
    };

    private static JsonObject TagIndexSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["totalCount"] = new JsonObject { ["type"] = "integer", ["description"] = "How many distinct tags." },
            ["items"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["tag"] = new JsonObject { ["type"] = "string" },
                        ["count"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "Published items carrying it, across every collection.",
                        },
                        ["occurrences"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "Where the tag is used, most used first.",
                            ["items"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["instance"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["description"] = "Plugin instance slug — the first path segment of its delivery URL.",
                                    },
                                    ["contentType"] = new JsonObject { ["type"] = "string" },
                                    ["field"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["description"] = "The content field the tag came from.",
                                    },
                                    ["count"] = new JsonObject { ["type"] = "integer" },
                                    ["url"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["description"] = "Delivery call returning exactly these items.",
                                    },
                                },
                            },
                        },
                    },
                },
            },
        },
    };
}
