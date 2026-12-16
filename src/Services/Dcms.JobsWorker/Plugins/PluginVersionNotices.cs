using System.Net;
using Dcms.AdminApi.Notifications;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Messaging.Email;
using Dcms.Shared.Security;

namespace Dcms.AdminApi.Plugins;

/// <summary>
/// The plugin-version notices (ADR 0047): a notification for the members who manage plugins, in
/// the app's environment, and the same news by email to them -- once per fact, the notification's
/// dedupe key deciding.
/// </summary>
public sealed class PluginVersionNotices(NotificationPublisher notifications, IEmailQueue email, ILogger<PluginVersionNotices> logger)
{
    public async Task RaiseAsync(
        PluginInstance app, string kind, NotificationSeverity severity, string dedupeKey,
        string pluginName, string from, string version, DateTimeOffset? date, string subject, string html, CancellationToken ct)
    {
        var request = new NotificationRequest(
            app.TenantId, kind, severity, PlatformPermissions.PluginsManage,
            NotificationKinds.TitleKey(kind), NotificationKinds.BodyKey(kind), dedupeKey,
            new { app = app.Name, plugin = pluginName, from, version, date = date?.ToString("yyyy-MM-dd") },
            LinkPath: $"/plugins/{app.Slug}", ResourceType: "plugin_instance", ResourceId: app.Id);
        using var rls = RlsScope.Environment(app.TenantId, app.EnvironmentId);
        if (await notifications.RaiseAsync(request, ct) == 0) return; // told already, or nobody to tell
        try
        {
            var to = await notifications.RecipientEmailsAsync(request, ct);
            if (to.Count == 0) return;
            await email.EnqueueAsync(new EmailMessage(to, subject, html, Purpose: "plugin-version", TenantId: app.TenantId, DedupeKey: dedupeKey), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The notification is stored; a mail that did not go out must not stop the sweep.
            logger.LogWarning(ex, "Mailing {Kind} for app {App} failed.", kind, app.Id);
        }
    }

    public static string Enc(string s) => WebUtility.HtmlEncode(s);
}
