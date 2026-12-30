using Dcms.Shared.Data.Sites;
using Dcms.Shared.Sites;
using Yarp.ReverseProxy.Forwarder;

namespace Dcms.SiteHost;

/// <summary>
/// The preview runner of a <see cref="SiteRenderMode.NodeApp"/> site (ADR 0052), at
/// <c>run-{site id}.{managed zone}</c>: a static page (apps/site-runner, which the console's image
/// carries under <c>/runner/</c>) that runs the site's packages and dev server in the visitor's browser.
///
/// <para><b>Why it has an address of its own.</b> That code runs in workers of the page that hosts it.
/// On the console's origin it could call admin-api as whoever is signed in; here it holds no cookie and
/// no token, and only the console may frame it. One address per site keeps the sites' browser storage,
/// where installed packages are kept, apart.</para>
/// </summary>
public static class SiteRunner
{
    public static void UseSiteRunner(this WebApplication app, IConfiguration configuration)
    {
        var zone = SiteBuild.ManagedZone(configuration["Domains:ManagedZone"]);
        var upstream = (configuration["Services:AdminSpa"] ?? "http://localhost:5173").TrimEnd('/') + "/runner";
        var console = configuration["Sites:ConsoleOrigin"] ?? "http://localhost:5173";
        var policy = string.Join("; ",
            $"frame-ancestors {console}",
            // The page itself: its own files, WebAssembly, and the workers it is made of.
            "default-src 'self'", "script-src 'self' 'unsafe-eval' 'wasm-unsafe-eval' blob:", "worker-src 'self' blob:",
            "style-src 'self' 'unsafe-inline'", "frame-src 'self'",
            // Packages come from npm. What the site itself asks for goes through the console's preview proxy.
            "connect-src 'self' data: https://registry.npmjs.org");

        app.UseWhen(context => DomainResolver.RunnerSite(context.Request.Host.Value ?? string.Empty, zone) is not null, branch =>
        {
            var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
            var client = new HttpMessageInvoker(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });
            branch.Run(async context =>
            {
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                // Neither a visitor's cookies nor their token are the static page's business.
                context.Request.Headers.Remove("Cookie");
                context.Request.Headers.Remove("Authorization");
                // The console's web server gives these files to nobody else: on its own origin they must not run.
                context.Request.Headers["X-Dcms-Runner"] = "1";
                context.Response.OnStarting(() =>
                {
                    var headers = context.Response.Headers;
                    headers.Remove("X-Frame-Options");
                    headers.ContentSecurityPolicy = policy;
                    // What makes the frame cross-origin isolated, which shared memory between workers needs.
                    headers["Cross-Origin-Embedder-Policy"] = "require-corp";
                    headers["Cross-Origin-Resource-Policy"] = "cross-origin";
                    headers["Service-Worker-Allowed"] = "/";
                    headers["X-Robots-Tag"] = "noindex, nofollow";
                    return Task.CompletedTask;
                });
                await forwarder.SendAsync(context, upstream, client);
            });
        });
    }
}
