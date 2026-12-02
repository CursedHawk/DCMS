using Dcms.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Dcms.UnitTests.Data;

/// <summary>
/// Every <c>dotnet ef</c> design-time factory builds its context from the one shared connection
/// string, and that string carries no password: <c>migrations add</c> never connects, and a
/// command that does takes it from <c>PGPASSWORD</c>.
/// </summary>
public class DesignTimeFactoryTests
{
    public static TheoryData<Type> Factories()
    {
        var data = new TheoryData<Type>();
        foreach (var type in typeof(DesignTimeConnection).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(IsFactory))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            data.Add(type);
        }
        return data;
    }

    [Fact]
    public void Every_context_in_the_data_assembly_has_a_factory()
        => Factories().Count.Should().BeGreaterThanOrEqualTo(21);

    [Theory]
    [MemberData(nameof(Factories))]
    public void The_factory_uses_the_shared_password_less_connection(Type factoryType)
    {
        var factory = Activator.CreateInstance(factoryType)!;
        var create = factoryType.GetInterfaces().Single(IsFactory).GetMethod("CreateDbContext")!;

        using var context = (DbContext)create.Invoke(factory, [Array.Empty<string>()])!;

        context.Database.GetConnectionString().Should().Be(DesignTimeConnection.String);
        DesignTimeConnection.String.Should().NotContainEquivalentOf("password");
    }

    private static bool IsFactory(Type i)
        => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>);
}
