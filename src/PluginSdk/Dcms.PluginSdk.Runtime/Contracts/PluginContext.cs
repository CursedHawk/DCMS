using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.PluginSdk.Runtime.Contracts;

/// <summary>
/// The tenant's enabled plugin instances, as the runtime sees them. Implemented over
/// <c>plugins.plugin_instances</c> (<see cref="CmsPluginInstanceStore"/>).
/// </summary>
public interface IPluginInstanceStore
{
    Task<IReadOnlyList<PluginInstanceContext>> ListEnabledAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// One instance by slug whether enabled or not — for the admin, which shows a switched-off
    /// plugin's data and screens. Never for serving a site.
    /// </summary>
    async Task<PluginInstanceContext?> FindAnyAsync(Guid tenantId, string slug, CancellationToken ct) =>
        (await ListEnabledAsync(tenantId, ct)).FirstOrDefault(i => string.Equals(i.Slug, slug, StringComparison.Ordinal));
}

/// <summary>
/// Builds <see cref="IPluginContext"/>s. Scoped, and loads the tenant's enabled instances once
/// per scope: every contract resolution in a request answers from that one read.
/// </summary>
public sealed class PluginContextFactory(PluginRegistry registry, IPluginInstanceStore store, IServiceProvider services)
{
    private (Guid Tenant, Guid Environment)? _loadedFor;
    private IReadOnlyList<PluginInstanceContext> _enabled = [];

    public async Task<IReadOnlyList<PluginInstanceContext>> EnabledInstancesAsync(Guid tenantId, CancellationToken ct)
    {
        // Per environment too: one scope (an environment deployment) reads several.
        var key = (tenantId, RlsScope.EnvironmentFor(tenantId) ?? tenantId);
        if (_loadedFor != key)
        {
            _enabled = await store.ListEnabledAsync(tenantId, ct);
            _loadedFor = key;
        }
        return _enabled;
    }

    /// <inheritdoc cref="IPluginInstanceStore.FindAnyAsync"/>
    public Task<PluginInstanceContext?> FindAnyInstanceAsync(Guid tenantId, string slug, CancellationToken ct) =>
        store.FindAnyAsync(tenantId, slug, ct);

    /// <summary>A context for <paramref name="pluginId"/>, optionally serving one of its instances.</summary>
    public async Task<IPluginContext> CreateAsync(
        Guid tenantId, string pluginId, PluginInstanceContext? instance, PluginActor actor, CancellationToken ct)
    {
        if (registry.Find(pluginId) is null)
        {
            throw new InvalidOperationException($"Unknown plugin '{pluginId}'.");
        }
        var enabled = await EnabledInstancesAsync(tenantId, ct);
        return new PluginContext(tenantId, pluginId, instance, actor, enabled, registry, services);
    }

    /// <summary>The actor of the current request or message, as plugins see it.</summary>
    public PluginActor CurrentActor() =>
        services.GetService<ICurrentActor>() is { } actor ? PluginActor.From(actor) : PluginActor.Anonymous;
}

/// <summary>
/// Holds the context an endpoint filter (or message handler) established for this scope, so
/// plugin handlers can take <see cref="IPluginContext"/> as a plain DI parameter.
/// </summary>
public sealed class PluginContextAccessor
{
    public IPluginContext? Current { get; set; }
}

/// <summary>
/// What DI hands out for <see cref="IPluginContext"/>. Minimal APIs bind handler parameters
/// before endpoint filters run, so the context cannot be captured at injection time; this view
/// reads the accessor on every member access instead, by which point the filter has set it.
/// </summary>
internal sealed class AmbientPluginContext(PluginContextAccessor accessor) : IPluginContext
{
    private IPluginContext Current => accessor.Current
        ?? throw new InvalidOperationException(
            "No plugin context in this scope: IPluginContext is only available inside a plugin route, event handler or job.");

    public Guid TenantId => Current.TenantId;
    public Guid EnvironmentId => Current.EnvironmentId;
    public string PluginId => Current.PluginId;
    public PluginInstanceContext? Instance => Current.Instance;
    public PluginActor Actor => Current.Actor;
    public IPluginContracts Contracts => Current.Contracts;
    public IPluginHooks Hooks => Current.Hooks;
}

internal sealed class PluginContext(
    Guid tenantId,
    string pluginId,
    PluginInstanceContext? instance,
    PluginActor actor,
    IReadOnlyList<PluginInstanceContext> enabled,
    PluginRegistry registry,
    IServiceProvider services) : IPluginContext, IPluginContracts
{
    public Guid TenantId => tenantId;

    /// <summary>The instance's environment, else the one in force for the tenant where the context was made (ADR 0028).</summary>
    public Guid EnvironmentId { get; init; } = instance?.EnvironmentId ?? RlsScope.EnvironmentFor(tenantId) ?? tenantId;
    public string PluginId => pluginId;
    public PluginInstanceContext? Instance => instance;
    public PluginActor Actor => actor;
    public IPluginContracts Contracts => this;
    public IPluginHooks Hooks => new PluginHookRunner(tenantId, pluginId, actor, enabled, registry, services);

    public T Get<T>(Guid? providerInstanceId = null) where T : class =>
        Resolve<T>(providerInstanceId, required: true)!;

    public T? TryGet<T>(Guid? providerInstanceId = null) where T : class
    {
        try
        {
            return Resolve<T>(providerInstanceId, required: false);
        }
        catch (Versions.PluginVersionUnavailableException)
        {
            return null; // the provider's build is unavailable: as if it were not there (ADR 0047)
        }
    }

    public IReadOnlyList<T> GetAll<T>() where T : class
    {
        var (registered, _) = Declared<T>();
        if (registered.Descriptor.IsPlatform)
        {
            return [Platform<T>(registered)];
        }
        // A provider whose build cannot be had (ADR 0047) is left out: it fails only its own app.
        var all = new List<T>();
        foreach (var candidate in Candidates(registered))
        {
            try
            {
                all.Add(Provide<T>(registered, candidate));
            }
            catch (Versions.PluginVersionUnavailableException)
            {
            }
        }
        return all;
    }

    public async Task<T> LinkedAsync<T>(string environment, string providerSlug, CancellationToken ct) where T : class
    {
        var (registered, _) = Declared<T>();
        return (T)await LinkedProxyAsync(registered, environment, providerSlug, byName: false, ct);
    }

    public async Task<JsonNode?> LinkedCallAsync(string environment, string providerSlug, string contract, string operation,
        JsonNode? input, CancellationToken ct)
    {
        var registered = (registry.FindContract(contract)
                          ?? registry.Contracts.Where(c => c.Descriptor.Name == contract).MaxBy(c => c.Descriptor.Major))
                         is { Descriptor.IsPlatform: false } found
            ? found
            : throw new ContractValidationException($"There is no contract '{contract}' to call in another environment.");
        var op = registered.Descriptor.FindOperation(operation)
                 ?? throw new ContractValidationException($"{registered.Descriptor.Id} has no operation '{operation}'.");
        var proxy = await LinkedProxyAsync(registered, environment, providerSlug, byName: true, ct);

        object? argument = null;
        if (op.InputType is { } inputType)
        {
            try
            {
                argument = (input ?? new JsonObject()).Deserialize(inputType, ContractDispatcher.Strict)
                           ?? throw new JsonException("Input is required.");
            }
            catch (JsonException e)
            {
                throw new ContractValidationException($"Invalid input for {registered.Descriptor.Name}/{op.Name}: {e.Message}");
            }
        }
        Task task;
        try
        {
            task = (Task)op.Method.Invoke(proxy, op.InputType is null ? [ct] : [argument, ct])!;
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
        await task;
        return op.OutputType is null ? null
            : JsonSerializer.SerializeToNode(task.GetType().GetProperty(nameof(Task<object>.Result))!.GetValue(task), ContractDescriptorBuilder.Json);
    }

    /// <summary>
    /// The provider of <paramref name="registered"/> in the linked environment, built and run as
    /// that environment, behind the link's checks (<see cref="LinkedContractProxy"/>). A call by
    /// name goes through a contracts link only; a typed one also takes a tables link, for the
    /// records contract.
    /// </summary>
    private async Task<object> LinkedProxyAsync(RegisteredContract registered, string environment, string providerSlug, bool byName, CancellationToken ct)
    {
        if (LinkedCall.Active)
        {
            throw new ContractAccessDeniedException("A call through an environment link cannot call through another.");
        }
        var descriptor = registered.Descriptor;
        var here = EnvironmentId;
        var link = await services.GetRequiredService<ContractLinks>().FindAsync(tenantId, here, environment, providerSlug, ct)
                   ?? throw new ContractAccessDeniedException($"This environment has no link to '{providerSlug}' in environment '{environment}'.");
        if (link.Kind == Shared.Data.Tenancy.EnvironmentLinkKinds.Tables && (byName || descriptor.Name != TablesContract))
        {
            throw new ContractAccessDeniedException($"A tables link reaches {TablesContract} only, through the records actions.");
        }

        // The provider is the target environment's instance, built and run as that environment.
        using (RlsScope.Environment(tenantId, link.TargetEnvironmentId))
        {
            var targetEnabled = await services.GetRequiredService<IPluginInstanceStore>().ListEnabledAsync(tenantId, ct);
            var provider = targetEnabled.FirstOrDefault(i => i.Slug == providerSlug && registered.ProvidedBy(i.PluginId) is not null)
                           ?? throw new ContractAccessDeniedException($"No enabled instance '{providerSlug}' in environment '{environment}' provides {descriptor.Id}.");
            var providerContext = new PluginContext(tenantId, provider.PluginId, provider, actor, targetEnabled, registry, services)
            {
                EnvironmentId = link.TargetEnvironmentId,
            };
            var implementation = registered.ProvidedBy(provider.PluginId)!.Implementation;
            var traced = typeof(ContractProxy).GetMethod(nameof(ContractProxy.Create))!.MakeGenericMethod(descriptor.ContractType)
                .Invoke(null, [Construct(implementation, providerContext), descriptor, pluginId, provider.PluginId, services])!;
            return typeof(LinkedContractProxy).GetMethod(nameof(LinkedContractProxy.Create))!.MakeGenericMethod(descriptor.ContractType)
                .Invoke(null, [traced, descriptor, link, tenantId, here, pluginId, services])!;
        }
    }

    private const string TablesContract = "dynamic-apps.records";

    private T? Resolve<T>(Guid? providerInstanceId, bool required) where T : class
    {
        var (registered, requirement) = Declared<T>();
        var descriptor = registered.Descriptor;
        if (descriptor.IsPlatform)
        {
            return Platform<T>(registered);
        }

        var provider = FindProviderInstance(registered, requirement, providerInstanceId);
        if (provider is null)
        {
            return required
                ? throw new InvalidOperationException(
                    $"No enabled instance of {string.Join(" or ", registered.ProviderPluginIds.Select(p => $"'{p}'"))} provides {descriptor.Id} for this tenant.")
                : null;
        }
        return Provide<T>(registered, provider);
    }

    /// <summary>The contract, and the caller's declaration of it — without which nothing resolves.</summary>
    private (RegisteredContract Registered, ContractRequirement Requirement) Declared<T>()
    {
        var registered = registry.FindContract(typeof(T))
            ?? throw new InvalidOperationException($"'{typeof(T).FullName}' is not a contract registered in this host.");
        var requirement = registry.Find(pluginId)!.Consumes?.FirstOrDefault(r => r.ContractId == registered.Descriptor.Id)
            ?? throw new InvalidOperationException(
                $"Plugin '{pluginId}' does not declare consuming {registered.Descriptor.Id}; add it to the manifest's Consumes.");
        return (registered, requirement);
    }

    // A platform contract acts for the caller: its implementation stamps the caller's tenant and
    // plugin id onto everything it touches.
    private T Platform<T>(RegisteredContract registered) where T : class =>
        ContractProxy.Create((T)Construct(registered.PlatformImplementation, this), registered.Descriptor, pluginId, null, services);

    // A plugin provider runs as itself, serving the chosen instance.
    private T Provide<T>(RegisteredContract registered, PluginInstanceContext provider) where T : class
    {
        var (implementation, providerServices) = Implementation(registered, provider);
        var providerContext = new PluginContext(tenantId, provider.PluginId, provider, actor, enabled, registry, services);
        return ContractProxy.Create((T)ContractActivator.Create(providerServices, implementation, providerContext),
            registered.Descriptor, pluginId, provider.PluginId, services);
    }

    /// <summary>
    /// The provider app's own build of the contract (ADR 0047): the current one, or the older major
    /// it is pinned to, built from that build's container.
    /// </summary>
    private (Type Implementation, IServiceProvider Services) Implementation(RegisteredContract registered, PluginInstanceContext provider)
    {
        var current = registered.ProvidedBy(provider.PluginId)!.Implementation;
        if (services.GetService<Versions.PluginVersionHost>() is not { } versions || versions.RunsCurrent(provider))
        {
            return (current, services);
        }
        var runtime = versions.For(provider);
        var provision = runtime.Plugin.Manifest.Provides?.FirstOrDefault(p => p.Contract == registered.Descriptor.ContractType)
            ?? throw new InvalidOperationException(
                $"App '{provider.Slug}' runs {provider.PluginId} {runtime.Version}, which does not provide {registered.Descriptor.Id}; upgrade it.");
        return (provision.Implementation, services.GetRequiredService<Versions.PluginVersionScopes>().For(runtime));
    }

    private object Construct(Type implementation, IPluginContext context) =>
        ContractActivator.Create(services, implementation, context);

    private List<PluginInstanceContext> Candidates(RegisteredContract registered) =>
        enabled.Where(i => registered.ProvidedBy(i.PluginId) is not null).ToList();

    private PluginInstanceContext? FindProviderInstance(
        RegisteredContract registered, ContractRequirement requirement, Guid? explicitId)
    {
        var candidates = Candidates(registered);
        if (explicitId is { } id)
        {
            return candidates.FirstOrDefault(i => i.InstanceId == id);
        }
        if (requirement.BindingConfigKey is { } key && BindingValue(key) is { } bound)
        {
            // An instance id or a slug. A binding that names a disabled or deleted instance
            // resolves to nothing rather than silently falling through to some other instance.
            return candidates.FirstOrDefault(i =>
                Guid.TryParse(bound, out var id) ? i.InstanceId == id : string.Equals(i.Slug, bound, StringComparison.Ordinal));
        }
        return candidates.Count switch
        {
            0 => null,
            1 => candidates[0],
            _ => throw new InvalidOperationException(
                $"Several instances provide {registered.Descriptor.Id}; " +
                $"plugin '{pluginId}' must bind one (BindingConfigKey), pass an instance id, or use GetAll."),
        };
    }

    private string? BindingValue(string configKey) =>
        instance?.Config.RootElement is { ValueKind: JsonValueKind.Object } root
        && root.TryGetProperty(configKey, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } bound
            ? bound
            : null;
}

/// <summary>Builds contract providers. They are never registered in DI, so nothing can reach one around the proxy.</summary>
internal static class ContractActivator
{
    /// <summary>Resolves the provider's dependencies from DI, handing it <paramref name="context"/> when its constructor asks for one.</summary>
    public static object Create(IServiceProvider services, Type implementation, IPluginContext context) =>
        implementation.GetConstructors()
            .Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IPluginContext)))
            ? ActivatorUtilities.CreateInstance(services, implementation, context)
            : ActivatorUtilities.CreateInstance(services, implementation);
}
