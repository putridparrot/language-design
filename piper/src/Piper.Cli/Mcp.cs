using System.Diagnostics;
using System.Reflection;
using System.Text;
using Piper.Mcp;

/// <summary>
/// <c>piper mcp [&lt;folder&gt;] [--trust]</c>: the compiler as an MCP server, for an AI agent to ask about the programs
/// in the folder (see <see cref="McpTools"/>).
/// </summary>
internal static class Mcp
{
    public const string Usage = """
        Usage:
          piper mcp [<folder>] [--trust]
                       Serve the Model Context Protocol over stdin and stdout, for an AI agent's client to start. It
                       answers about the programs in <folder> (default: the current one). Without --trust, nothing
                       that could run their code is done: plugins, packages and assemblies of their own aren't loaded,
                       and tests can't be run.
        """;

    public static async Task<int> RunAsync(string[] arguments)
    {
        var trusted = arguments.Contains("--trust");
        var others = arguments.Where(a => a != "--trust").ToList();
        if (others.Count > 1 || others.Any(a => a.StartsWith('-')))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        var folder = others.FirstOrDefault() ?? ".";
        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"There's no folder {folder}.");
            return 2;
        }

        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        // Only messages may go to stdout, so anything a plugin prints goes to stderr, which clients log.
        Console.SetOut(Console.Error);
        return await new PiperMcpServer(new McpTools(folder, trusted, RunPiperAsync)).RunAsync(input, output);
    }

    /// <summary>Set for the piper that <see cref="RunPiperAsync"/> runs, so it writes UTF-8, not the console's code page.</summary>
    public const string Utf8Variable = "PIPER_MCP_UTF8";

    /// <summary>Runs this same piper again, stopping it and all it started if <paramref name="cancellation"/> says so.</summary>
    private static async Task<(int ExitCode, string Output, string Error)> RunPiperAsync(IReadOnlyList<string> arguments, string folder, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = folder,
            // Its own, closed at once: a program that reads input mustn't read the protocol's.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // On Windows, a console of its own (unseen), so its code page isn't the client's console's.
            CreateNoWindow = true,
        };
        start.Environment[Utf8Variable] = "1";
        // Started as `dotnet piper.dll`, not by its launcher.
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return (process.ExitCode, await output, await error);
    }
}
