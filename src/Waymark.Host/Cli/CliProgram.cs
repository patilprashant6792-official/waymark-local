using System.ComponentModel;
using System.Diagnostics;
using Waymark.Host.Edge;
using Waymark.Host.Ui;

namespace Waymark.Host.Cli;

/// <summary>Runs a command of the waymark tool. The server is not started here: Program.cs goes on by itself for <see cref="CliVerb.Serve"/>.</summary>
public static class CliProgram
{
    private const int Ok = 0;
    private const int Failed = 1;
    private const int WrongUse = 2;

    internal const string Help = """
        Waymark gives Claude your real codebase, on your own computer.

        Usage: waymark <command>

          install      Install Waymark for you, or put this version in place of the installed one. Your data stays.
          update       Get the newest version from nuget.org and install it.
          uninstall    Remove Waymark and keep your data. With --remove-data, your data goes too.
          open         Open the admin page, and start Waymark first when it is not running.
          start, stop  Start or stop Waymark. It also starts when you sign in.
          status       Say whether Waymark is installed and running.
          mcp          Connect an MCP client on this computer to the running Waymark (stdio).
                       Needs an access key in WAYMARK_ACCESS_KEY.
          --version    Show the version of this command.

        New here? Run: waymark install
        """;

    /// <returns>The exit code: 0 done, 1 failed, 2 wrong use, or what the install script returned.</returns>
    public static async Task<int> RunAsync(CliCommand command, PackageLayout layout, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(command);
        switch (command.Verb)
        {
            case CliVerb.Help:
                await output.WriteLineAsync(Help);
                return Ok;
            case CliVerb.Version:
                await output.WriteLineAsync(AppInfo.Version);
                return Ok;
            case CliVerb.Mcp:
                return await RunBridgeAsync(error);
            case CliVerb.Invalid:
                await error.WriteLineAsync($"{command.Problem} Run 'waymark help' for the commands.");
                return WrongUse;
            case CliVerb.Serve:
                throw new ArgumentException("The server is started by Program.cs.", nameof(command));
            default:
                return await RunScriptAsync(InstallScript.For(command, layout, AppInfo.Version, OperatingSystem.IsWindows(), Environment.ProcessId), output, error);
        }
    }

    private static async Task<int> RunScriptAsync(ProcessStartInfo start, TextWriter output, TextWriter error)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            await error.WriteLineAsync("Waymark runs on Windows and macOS only.");
            return Failed;
        }

        try
        {
            using var script = Process.Start(start) ?? throw new InvalidOperationException("The install script did not start.");
            if (start.UseShellExecute)
            {
                await output.WriteLineAsync("The update goes on in its own window.");
                return Ok;
            }

            await script.WaitForExitAsync();
            return script.ExitCode;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            await error.WriteLineAsync($"Waymark: {start.FileName} could not be started: {ex.Message}");
            return Failed;
        }
    }

    private static async Task<int> RunBridgeAsync(TextWriter error)
    {
        EdgeOptions edge;
        try
        {
            // The same variables the installed Waymark and its scripts read: Waymark__AdminPort and Waymark__McpPort.
            edge = EdgeOptions.FromConfiguration(new ConfigurationBuilder().AddEnvironmentVariables().Build());
        }
        catch (InvalidOperationException ex)
        {
            await error.WriteLineAsync("Waymark: " + ex.Message);
            return WrongUse;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, pressed) =>
        {
            pressed.Cancel = true;
            stop.Cancel();
        };
        return await BridgeProgram.RunAsync(edge, Environment.GetEnvironmentVariable(BridgeProgram.KeyVariable), error, stop.Token) ? Ok : Failed;
    }
}
