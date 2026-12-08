using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// An environment's variables and secrets, and where its configuration uses them (ADR 0044):
/// configuration says <c>${{ vars.NAME }}</c>, each environment holds its own value, and the
/// same configuration deploys everywhere. A secret's value is written and never read back.
/// </summary>
public static class EnvironmentVariableEndpoints
{
    private const int MaxValue = 4096;

    public static IEndpointRouteBuilder MapEnvironmentVariableEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/environments/{id:guid}/variables", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, IPermissionResolver permissions,
            EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            var variables = await migrator.VariablesAsync(environment, ct);
            var uses = await migrator.UsesAsync(environment, ct);
            return Results.Ok(new
            {
                variables = variables.Select(v => new { name = v.Name, value = v.IsSecret ? null : v.Value, secret = v.IsSecret, updatedAt = v.UpdatedAt }),
                uses = uses.OrderBy(u => u.Kind).ThenBy(u => u.Key).ThenBy(u => u.Path)
                    .Select(u => new { kind = u.Kind, key = u.Key, path = u.Path, expression = u.Expression }),
            });
        }).RequireAuthorization().PermissionExempt(Gate)
          .Cli("environments.variables", "This environment's variables (secrets without their values) and where its configuration uses them.", CliRisk.Read, crossEnvironment: true);

        app.MapPut("/api/admin/environments/{id:guid}/variables/{name}", async (
            Guid id, string name, VariableRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, EnvironmentMigrator migrator, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (body.Value is null || body.Value.Length > MaxValue) return Results.BadRequest(new { error = $"Give a value of at most {MaxValue} characters." });
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            var result = await Refused(audit, () => migrator.SetVariableAsync(environment, name, body.Value,
                body.Secret, new EnvironmentApplier(me.UserId, me.IsSuperAdmin), ct));
            audit.Declared?.For("environment_variable", null, name).With("secret", body.Secret);
            return result ?? Results.NoContent();
        }).RequireAuthorization().PermissionExempt(Gate)
          .WithAudit(AuditActions.EnvironmentVariableSet, "environment_variable")
          .Cli("environments.set-variable", "Sets a variable (or, with secret, a write-only secret) in this environment and re-applies the configuration using it.", CliRisk.Safe, crossEnvironment: true);

        app.MapDelete("/api/admin/environments/{id:guid}/variables/{name}", async (
            Guid id, string name, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, IPermissionResolver permissions,
            EnvironmentMigrator migrator, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            var result = await Refused(audit, () => migrator.DeleteVariableAsync(environment, name, new EnvironmentApplier(me.UserId, me.IsSuperAdmin), ct));
            audit.Declared?.For("environment_variable", null, name);
            return result ?? Results.NoContent();
        }).RequireAuthorization().PermissionExempt(Gate)
          .WithAudit(AuditActions.EnvironmentVariableDeleted, "environment_variable")
          .Cli("environments.delete-variable", "Removes a variable nothing in this environment's configuration uses.", CliRisk.Dangerous, crossEnvironment: true);

        app.MapGet("/api/admin/environments/{id:guid}/items", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, IPermissionResolver permissions,
            EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            var items = await migrator.ExportAsync(environment, ct);
            return Results.Ok(items.SelectMany(k => k.Value.Values.OrderBy(i => i.Key, StringComparer.Ordinal)
                .Select(i => new { kind = k.Key, key = i.Key, label = i.Label ?? i.Key, value = i.Value })));
        }).RequireAuthorization().PermissionExempt(Gate)
          .Cli("environments.items", "This environment's configuration as deployments see it: every item of every kind, with its variables as expressions.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/{id:guid}/bindings", async (
            Guid id, BindRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, EnvironmentMigrator migrator, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (body.Kind is not { Length: > 0 } || body.Key is not { Length: > 0 } || body.Path is not { Length: > 0 } || body.Expression is not { Length: > 0 and <= MaxValue })
            {
                return Results.BadRequest(new { error = "Name the item (kind, key), the setting (path) and the expression." });
            }
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            var result = await Refused(audit, () => migrator.BindVariableAsync(environment, body.Kind, body.Key, body.Path,
                body.Expression, new EnvironmentApplier(me.UserId, me.IsSuperAdmin), ct));
            audit.Declared?.For("config_binding", null, $"{body.Kind}/{body.Key}").With("path", body.Path).With("expression", body.Expression);
            return result ?? Results.NoContent();
        }).RequireAuthorization().PermissionExempt(Gate)
          .WithAudit(AuditActions.EnvironmentVariableBound, "config_binding")
          .Cli("environments.bind-variable", "Makes one setting of an item (a JSON pointer, or $secrets/NAME) come from a variable, as configuration that deploys.", CliRisk.Safe, crossEnvironment: true);

        app.MapDelete("/api/admin/environments/{id:guid}/bindings", async (
            Guid id, string kind, string key, string path, ITenantContext tenant, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, EnvironmentMigrator migrator, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (await TargetAsync(id, tenant, environments, me, permissions, ct) is not { } environment) return Results.NotFound();
            await migrator.UnbindVariableAsync(environment, kind, key, path, ct);
            audit.Declared?.For("config_binding", null, $"{kind}/{key}").With("path", path);
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(Gate)
          .WithAudit(AuditActions.EnvironmentVariableUnbound, "config_binding")
          .Cli("environments.unbind-variable", "Stops a setting coming from a variable; it keeps the value it has.", CliRisk.Safe, crossEnvironment: true);

        return app;
    }

    // The gate the endpoint table cannot see: the environment is the one the path names, not the request's.
    private const string Gate = "environments:manage in the environment the path names, checked in the handler (TargetAsync).";

    /// <summary>The workspace's environment <paramref name="id"/>, when the caller manages environments there; null otherwise.</summary>
    private static async Task<TenantEnvironment?> TargetAsync(Guid id, ITenantContext tenant, EnvironmentStore environments,
        CurrentUser me, IPermissionResolver permissions, CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId || await environments.GetAsync(tenantId, id, ct) is not { } target) return null;
        if (me.IsSuperAdmin) return target;
        if (me.UserId is not { } userId) return null;
        using var rls = target.Scope();
        return (await permissions.GetPermissionsAsync(tenantId, userId, ct)).Contains(PlatformPermissions.EnvironmentsManage) ? target : null;
    }

    /// <summary>Runs <paramref name="work"/>; a refusal is 409 with its reason, and nothing is audited.</summary>
    private static async Task<IResult?> Refused(IAuditRecorder audit, Func<Task> work)
    {
        try
        {
            await work();
            return null;
        }
        catch (EnvironmentMigrationException ex)
        {
            audit.Discard(audit.Declared!);
            return Results.Conflict(new { error = ex.Key, detail = ex.Detail });
        }
    }

    private sealed record VariableRequest(string? Value, bool Secret);
    private sealed record BindRequest(string? Kind, string? Key, string? Path, string? Expression);
}
