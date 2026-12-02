using System.Text.Json.Nodes;

namespace Dcms.Functions;

/// <summary>
/// HttpClient's way out of the sandbox (ADR 0031): every request becomes the run's
/// <c>http.fetch</c> host call, so only the hosts in uses.egress answer and a secret's
/// <see cref="SecretsApi.Ref"/> works in its URL and headers. The sandbox has no network of its own.
/// </summary>
internal sealed class BrokerHandler : HttpMessageHandler
{
    private static readonly HashSet<int> NullBody = [101, 103, 204, 205, 304];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var ctx = Context.Current ?? throw new HttpRequestException("There is no run to send this request for.");
        var headers = new JsonObject();
        foreach (var (name, values) in request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()))
        {
            headers[name.ToLowerInvariant()] = string.Join(", ", values);
        }
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        JsonNode? answer;
        try
        {
            answer = await ctx.CallAsync("http.fetch", new JsonObject
            {
                ["url"] = request.RequestUri?.ToString(),
                ["method"] = request.Method.Method,
                ["headers"] = headers,
                ["bodyBase64"] = body is null ? null : Convert.ToBase64String(body),
                ["redirect"] = "follow",
                ["raw"] = true,
            });
        }
        catch (HostException e)
        {
            // What code written against HttpClient catches: a host not in uses.egress, a timeout.
            throw new HttpRequestException(e.Message, e);
        }
        var status = answer?["status"]?.GetValue<int>() ?? 0;
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(NullBody.Contains(status) || answer?["bodyBase64"]?.GetValue<string>() is not { } encoded
                ? [] : Convert.FromBase64String(encoded)),
        };
        if (answer?["url"]?.GetValue<string>() is { } url && Uri.TryCreate(url, UriKind.Absolute, out var final))
        {
            // Where it ended up after redirects, as HttpClient's own handler says.
            request.RequestUri = final;
        }
        foreach (var (name, value) in answer?["headers"] as JsonObject ?? [])
        {
            var text = value?.GetValue<string>() ?? "";
            if (!response.Headers.TryAddWithoutValidation(name, text))
            {
                response.Content.Headers.TryAddWithoutValidation(name, text);
            }
        }
        return response;
    }
}
