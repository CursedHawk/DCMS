using System.Reflection;
using System.Runtime.CompilerServices;

namespace Dcms.PluginSdk.Tests;

/// <summary>
/// ADR 0047: an older plugin build binds to the host's current SDK and <c>.Api</c> assemblies, so
/// within a contract major nothing it may use is removed or changed, and no interface it may
/// implement gains a member without a body. The surface is kept in <c>ApiSurface/*.txt</c>;
/// <c>DCMS_UPDATE_API_SURFACE=1 dotnet test --filter ApiSurfaceTests</c> writes it after an addition.
/// </summary>
public sealed class ApiSurfaceTests
{
    private static readonly string Dir = Path.Combine(Root(), "tests", "Dcms.PluginSdk.Tests", "ApiSurface");

    public static TheoryData<string> Assemblies()
    {
        var names = new TheoryData<string> { typeof(Dcms.PluginSdk.Abstractions.IPlugin).Assembly.GetName().Name! };
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "Dcms.Plugins.*.Api.dll").Order(StringComparer.Ordinal))
        {
            names.Add(Path.GetFileNameWithoutExtension(file));
        }
        return names;
    }

    [Theory, MemberData(nameof(Assemblies))]
    public void Older_builds_still_bind(string assembly)
    {
        var current = Surface(Assembly.Load(assembly));
        var path = Path.Combine(Dir, assembly + ".txt");
        if (Environment.GetEnvironmentVariable("DCMS_UPDATE_API_SURFACE") == "1" || !File.Exists(path))
        {
            Environment.GetEnvironmentVariable("CI").Should().BeNull($"{assembly}'s surface is recorded locally and committed");
            File.WriteAllLines(path, current);
            return;
        }
        var baseline = File.ReadAllLines(path).ToHashSet(StringComparer.Ordinal);
        var now = current.ToHashSet(StringComparer.Ordinal);
        var removed = baseline.Where(l => !now.Contains(l)).ToList();
        var knownTypes = baseline.Select(l => l.Split(" :: ")[0]).ToHashSet(StringComparer.Ordinal);
        var newRequired = current.Where(l => !baseline.Contains(l) && l.EndsWith(" [abstract]", StringComparison.Ordinal)
                                            && l.StartsWith("interface ", StringComparison.Ordinal) && knownTypes.Contains(l.Split(" :: ")[0])).ToList();
        removed.Concat(newRequired).Should().BeEmpty(
            "older plugin builds bind to these: keep the old member (a new record property is an init property, a new interface "
            + "member has a body), or make it a new contract major. Additions: DCMS_UPDATE_API_SURFACE=1 rewrites the file.");
    }

    private static List<string> Surface(Assembly assembly)
    {
        var lines = new List<string>();
        foreach (var type in assembly.GetExportedTypes())
        {
            var head = $"{Kind(type)} {Name(type)}";
            lines.Add(head);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var m in type.GetMembers(flags))
            {
                if (Line(m) is { } line) lines.Add($"{head} :: {line}");
            }
        }
        return [.. lines.Distinct().Order(StringComparer.Ordinal)];
    }

    private static string? Line(MemberInfo m) => m switch
    {
        ConstructorInfo c when Visible(c) => $".ctor({Params(c)})",
        MethodInfo x when Visible(x) && !x.IsSpecialName =>
            $"{(x.IsStatic ? "static " : "")}{Name(x.ReturnType)} {x.Name}{Generic(x)}({Params(x)}){(x.IsAbstract && x.DeclaringType!.IsInterface ? " [abstract]" : "")}",
        PropertyInfo p when (p.GetMethod is { } g && Visible(g)) || (p.SetMethod is { } s0 && Visible(s0)) =>
            $"{Name(p.PropertyType)} {p.Name}{Indexer(p)} {{{(p.GetMethod is { } get && Visible(get) ? " get;" : "")}{Setter(p)} }}"
            + ((p.GetMethod ?? p.SetMethod)!.IsAbstract && p.DeclaringType!.IsInterface ? " [abstract]" : ""),
        FieldInfo f when f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly =>
            $"{(f.IsStatic ? "static " : "")}{(f.IsLiteral ? "const " : "")}{Name(f.FieldType)} {f.Name}",
        EventInfo e when e.AddMethod is { } a && Visible(a) => $"event {Name(e.EventHandlerType!)} {e.Name}",
        _ => null,
    };

    private static bool Visible(MethodBase m) => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly;

    private static string Setter(PropertyInfo p) =>
        p.SetMethod is not { } set || !Visible(set) ? ""
        : set.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) ? " init;" : " set;";

    private static string Indexer(PropertyInfo p) =>
        p.GetIndexParameters() is { Length: > 0 } ps ? "[" + string.Join(", ", ps.Select(x => Name(x.ParameterType))) + "]" : "";

    private static string Params(MethodBase m) => string.Join(", ", m.GetParameters().Select(p => Name(p.ParameterType) + (p.IsOptional ? " = …" : "")));

    private static string Generic(MethodInfo m) => m.IsGenericMethodDefinition ? "<" + string.Join(", ", m.GetGenericArguments().Select(a => a.Name)) + ">" : "";

    private static string Kind(Type t) =>
        t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : typeof(Delegate).IsAssignableFrom(t) ? "delegate" : "class";

    private static string Name(Type t)
    {
        if (t.IsGenericParameter) return t.Name;
        if (t.IsByRef) return Name(t.GetElementType()!) + "&";
        if (t.IsArray) return Name(t.GetElementType()!) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            var name = (def.FullName ?? def.Name).Split('`')[0];
            return name + "<" + string.Join(", ", t.GetGenericArguments().Select(Name)) + ">";
        }
        return t.FullName ?? t.Name;
    }

    private static string Root([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}
