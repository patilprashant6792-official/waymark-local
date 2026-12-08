using System.Globalization;
using System.Text.Json;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// Reads the command line of other processes, which .NET does not expose: <c>/bin/ps</c> on macOS and Linux, and on Windows one CIM query through
/// the system's own PowerShell, started by absolute path with a fixed command in which only a process id Waymark formats itself appears.
/// </summary>
public class ProcessCommandLines(ProcessRunner runner)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>The command line of one process; null when it cannot be read (ended, no rights, the tool is missing).</summary>
    public virtual async Task<string?> TryGetAsync(int pid, CancellationToken ct)
    {
        if (pid <= 0)
        {
            return null;
        }

        var id = pid.ToString(CultureInfo.InvariantCulture);
        var (program, arguments) = OperatingSystem.IsWindows()
            ? (PowerShellPath(), PowerShellArguments($"(Get-CimInstance Win32_Process -Filter \"ProcessId={id}\").CommandLine"))
            : ("/bin/ps", (IReadOnlyList<string>)["-o", "command=", "-p", id]);
        if (program is null || !File.Exists(program))
        {
            return null;
        }

        var (code, output) = await runner.CaptureAsync(program, arguments, Limit, ct).ConfigureAwait(false);
        var text = output.Trim();
        return code == 0 && text.Length > 0 ? text : null;
    }

    /// <summary>Every process with its command line; empty when the list cannot be read.</summary>
    public virtual async Task<IReadOnlyList<(int Pid, string CommandLine)>> ListAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var shell = PowerShellPath();
            if (shell is null || !File.Exists(shell))
            {
                return [];
            }

            var (code, json) = await runner.CaptureAsync(
                shell,
                PowerShellArguments("Get-CimInstance Win32_Process | Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress"),
                Limit * 2,
                ct).ConfigureAwait(false);
            return code == 0 ? ParseCimJson(json) : [];
        }

        if (!File.Exists("/bin/ps"))
        {
            return [];
        }

        var (psCode, output) = await runner.CaptureAsync("/bin/ps", ["-axo", "pid=,command="], Limit, ct).ConfigureAwait(false);
        return psCode == 0 ? ParsePs(output) : [];
    }

    public static IReadOnlyList<(int Pid, string CommandLine)> ParsePs(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var list = new List<(int, string)>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && int.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                list.Add((pid, line[(space + 1)..].Trim()));
            }
        }

        return list;
    }

    public static IReadOnlyList<(int Pid, string CommandLine)> ParseCimJson(string json)
    {
        var list = new List<(int, string)>();
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToList() : [document.RootElement];
            foreach (var item in items)
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("ProcessId", out var id) && id.TryGetInt32(out var pid)
                    && item.TryGetProperty("CommandLine", out var line) && line.ValueKind == JsonValueKind.String)
                {
                    list.Add((pid, line.GetString() ?? string.Empty));
                }
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return list;
    }

    private static string? PowerShellPath()
    {
        var system = Environment.SystemDirectory;
        return string.IsNullOrEmpty(system) ? null : Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private static IReadOnlyList<string> PowerShellArguments(string command) => ["-NoProfile", "-NonInteractive", "-Command", command];
}
