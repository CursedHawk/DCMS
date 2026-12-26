using System.Net;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// Answers 404 at the old name of a renamed repository. Forgejo redirects it, and a redirect is
/// followed without the token: for a private repository that ended in a 404, which callers read as
/// "none of that name", but where Forgejo has everyone sign in (REQUIRE_SIGNIN_VIEW) it ends in a
/// refusal. <see cref="ForgejoClient.RenamedToAsync"/> asks for the new name with a handler of its own.
/// </summary>
internal sealed class ForgejoRedirectIsNotFound() : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false })
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode is >= 300 and < 400) response.StatusCode = HttpStatusCode.NotFound;
        return response;
    }
}
