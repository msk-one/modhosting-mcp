namespace ModHostingMcp.Client;

/// <summary>The client could not start the ModHosting MCP server; the message says how to fix it.</summary>
public sealed class ServerStartException(string message, Exception inner) : Exception(message, inner);

/// <summary>Finds the command that starts the ModHosting MCP server for the stdio transport.</summary>
public static class ServerLocator
{
    /// <summary>The program name the client falls back to when no server is found: it must then be on PATH.</summary>
    public const string PathFallback = "modhosting-mcp-server";

    private static readonly string[] Configurations = ["Release", "Debug"];

    /// <summary>
    /// Resolves the launch command, in this order: an explicit --server-bin; a server binary next to the client;
    /// the build output of a clone, found by walking up from each start directory (the current directory first,
    /// then the client's own folder, so a client run from outside the clone still finds its own repository);
    /// `dotnet run` on that clone's server project; and last the program name on PATH.
    /// </summary>
    public static (string Command, IReadOnlyList<string> Arguments) Resolve(
        string? explicitServerBin, string? sitesFilter, string clientDirectory, params string[] startDirectories)
    {
        var extra = new List<string> { "--transport", "stdio" };
        if (!string.IsNullOrWhiteSpace(sitesFilter))
        {
            extra.Add("--sites");
            extra.Add(sitesFilter);
        }

        if (!string.IsNullOrWhiteSpace(explicitServerBin))
        {
            return explicitServerBin.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? ("dotnet", [explicitServerBin, .. extra])
                : (explicitServerBin, extra);
        }

        var siblingExe = Path.Combine(clientDirectory, OperatingSystem.IsWindows() ? "modhosting-mcp-server.exe" : "modhosting-mcp-server");
        if (File.Exists(siblingExe))
        {
            return (siblingExe, extra);
        }

        var siblingDll = Path.Combine(clientDirectory, "modhosting-mcp-server.dll");
        if (File.Exists(siblingDll))
        {
            return ("dotnet", [siblingDll, .. extra]);
        }

        string? project = null;
        foreach (var start in startDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var serverDir = Path.Combine(dir.FullName, "src", "ModHostingMcp.Server");
                var serverProj = Path.Combine(serverDir, "ModHostingMcp.Server.csproj");
                if (!File.Exists(serverProj))
                {
                    continue;
                }

                foreach (var cfg in Configurations)
                {
                    var dll = Path.Combine(serverDir, "bin", cfg, "net10.0", "modhosting-mcp-server.dll");
                    if (File.Exists(dll))
                    {
                        return ("dotnet", [dll, .. extra]);
                    }
                }

                project ??= serverProj;
                break;
            }
        }

        return project is not null
            ? ("dotnet", ["run", "--project", project, "--no-launch-profile", "--", .. extra])
            : (PathFallback, extra);
    }

    /// <summary>What to tell the user when the server could not be started.</summary>
    public static string StartFailureHint(string command) => command == PathFallback
        ? "The client found no ModHosting MCP server: none next to the client, no build in a clone above the current " +
          "folder or the client's folder, and no 'modhosting-mcp-server' on PATH. Build it with " +
          "'dotnet build src/ModHostingMcp.Server -c Release' in your clone, or pass --server-bin <path to modhosting-mcp-server.dll>."
        : $"The ModHosting MCP server could not be started with '{command}'. Check the path, or pass --server-bin <path to modhosting-mcp-server.dll>.";
}
