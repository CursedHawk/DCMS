using Dcms.Shared.Audit;
using OpenIddict.Abstractions;

namespace Dcms.Identity;

/// <summary>
/// Deletes the rows OpenIddict keeps for tokens and authorizations that can no longer be used.
/// Every access token writes one and lives ten minutes, so nothing else keeps the tables from
/// growing for ever. Each replica may run it: what one deleted the other does not find.
/// </summary>
public sealed class TokenPruner(IServiceScopeFactory scopes, TimeProvider clock, ILogger<TokenPruner> logger) : BackgroundService
{
    // As long as a refresh token lives, so nothing still usable is old enough to be looked at.
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Soon after a start and then daily: with a deploy a day, a plain daily timer would never fire.
        await Task.Delay(TimeSpan.FromMinutes(5), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PruneAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Deleting expired sign-in tokens failed; the next daily pass tries again.");
            }
            await Task.Delay(TimeSpan.FromDays(1), clock, stoppingToken);
        }
    }

    public async Task PruneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        // Housekeeping of rows nobody can use, not acts anyone needs in the audit log.
        using var quiet = scope.ServiceProvider.GetRequiredService<AuditScope>().SuppressBulkCapture();
        var before = clock.GetUtcNow() - KeepFor;
        // Tokens first: an authorization is only finished once no token hangs on it.
        var tokens = await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(before, ct);
        var authorizations = await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(before, ct);
        logger.LogInformation("Deleted {Tokens} expired sign-in tokens and {Authorizations} authorizations.", tokens, authorizations);
    }
}
