using System.Diagnostics;

namespace Dcms.IntegrationTests.Functions;

/// <summary>
/// dcms-csc with its refs/, what script-runner's image compiles C# functions with (ADR 0030),
/// published from this checkout as its Dockerfile does. The C# worker that runs them (ADR 0041)
/// is beside the tests already, as script-runner's own reference.
/// </summary>
public sealed class DotnetFunctionsRuntime : IAsyncLifetime
{
    public string CompilerPath { get; private set; } = "";
    private string? _root;

    public async ValueTask InitializeAsync()
    {
        if (!DockerFactAttribute.Available || !OperatingSystem.IsLinux())
        {
            return;
        }
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Dcms.sln")))
        {
            repo = repo.Parent;
        }
        _root = Directory.CreateTempSubdirectory("dcms-dotnet-fn-").FullName;
        await PublishAsync(Path.Combine(repo!.FullName, "src/Services/Dcms.ScriptRunner.CSharp/Dcms.ScriptRunner.CSharp.csproj"), Path.Combine(_root, "csc"));
        CompilerPath = Path.Combine(_root, "csc", "dcms-csc.dll");
    }

    private static async Task PublishAsync(string project, string output)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["publish", project, "-c", "Release", "-o", output, "--nologo"])
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet publish {Path.GetFileName(project)} failed:\n{await stdout}\n{await stderr}");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_root is not null && Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        return ValueTask.CompletedTask;
    }
}
