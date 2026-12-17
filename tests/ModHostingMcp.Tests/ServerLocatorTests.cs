using ModHostingMcp.Client;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ServerLocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("modmcp-locator-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Clone(bool built)
    {
        var clone = Path.Combine(_root, "clone");
        var server = Path.Combine(clone, "src", "ModHostingMcp.Server");
        Directory.CreateDirectory(server);
        File.WriteAllText(Path.Combine(server, "ModHostingMcp.Server.csproj"), "<Project />");
        if (built)
        {
            var bin = Path.Combine(server, "bin", "Release", "net10.0");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "modhosting-mcp-server.dll"), "");
        }

        var client = Path.Combine(clone, "src", "ModHostingMcp.Client", "bin", "Release", "net10.0");
        Directory.CreateDirectory(client);
        return client;
    }

    private string Elsewhere()
    {
        var dir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ClientRunFromOutsideTheClone_FindsTheBuiltServerThroughItsOwnFolder()
    {
        var client = Clone(built: true);
        var (command, args) = ServerLocator.Resolve(null, null, client, Elsewhere(), client);

        Assert.Equal("dotnet", command);
        Assert.EndsWith("modhosting-mcp-server.dll", args[0]);
        Assert.Equal(["--transport", "stdio"], args.Skip(1).ToList());
    }

    [Fact]
    public void UnbuiltClone_FallsBackToDotnetRun()
    {
        var client = Clone(built: false);
        var (command, args) = ServerLocator.Resolve(null, "moddb", client, Elsewhere(), client);

        Assert.Equal("dotnet", command);
        Assert.Equal("run", args[0]);
        Assert.EndsWith("ModHostingMcp.Server.csproj", args[2]);
        Assert.Equal(["--transport", "stdio", "--sites", "moddb"], args.SkipWhile(a => a != "--transport").ToList());
    }

    [Fact]
    public void ExplicitDll_RunsThroughDotnet()
    {
        var (command, args) = ServerLocator.Resolve("/opt/server/modhosting-mcp-server.dll", null, Elsewhere(), Elsewhere());
        Assert.Equal("dotnet", command);
        Assert.Equal("/opt/server/modhosting-mcp-server.dll", args[0]);
    }

    [Fact]
    public void NothingFound_FallsBackToPathAndTheHintSaysHowToFixIt()
    {
        var (command, _) = ServerLocator.Resolve(null, null, Elsewhere(), Elsewhere());

        Assert.Equal(ServerLocator.PathFallback, command);
        var hint = ServerLocator.StartFailureHint(command);
        Assert.Contains("dotnet build src/ModHostingMcp.Server", hint);
        Assert.Contains("--server-bin", hint);
    }
}
