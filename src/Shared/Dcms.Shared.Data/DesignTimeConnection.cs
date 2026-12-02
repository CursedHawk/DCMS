namespace Dcms.Shared.Data;

/// <summary>
/// The connection string the <c>IDesignTimeDbContextFactory</c>s hand to <c>dotnet ef</c>.
/// <c>migrations add</c> never connects; for a command that does, Npgsql takes the password
/// from <c>PGPASSWORD</c>, so none is written here.
/// </summary>
public static class DesignTimeConnection
{
    public const string String = "Host=localhost;Port=5432;Database=dcms;Username=dcms";
}
