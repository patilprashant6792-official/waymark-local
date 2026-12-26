using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>
/// The program of an installed app while a session uses it. It is started directly: the MCP library's own transport goes through cmd.exe on Windows, which
/// takes the quotes off a path such as C:\Program Files\nodejs\node.exe as soon as another argument has a space too.
/// </summary>
internal sealed class AppProcess : IAsyncDisposable
{
    private static readonly TimeSpan KillLimit = TimeSpan.FromSeconds(5);
    private readonly Process _process;
    private readonly TimeSpan _endLimit;
    private int _ended;

    private AppProcess(Process process, TimeSpan endLimit)
    {
        _process = process;
        _endLimit = endLimit;
    }

    public Stream Input => _process.StandardInput.BaseStream;

    public Stream Output => _process.StandardOutput.BaseStream;

    /// <param name="onError">Gets each line of its error output.</param>
    /// <param name="endLimit">How long it may take to end by itself once its input is closed.</param>
    public static AppProcess Start(ConnectorProgram program, Action<string> onError, TimeSpan endLimit)
    {
        var process = new Process { StartInfo = InfoOf(program.File, program.Arguments, program.Folder, program.Environment) };
        process.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is { } text)
            {
                onError(text);
            }
        };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new ConnectorUnavailableException("Its program did not start: " + ConnectorRules.OneLine(ex.Message, 300), ex);
        }

        process.BeginErrorReadLine();
        return new AppProcess(process, endLimit);
    }

    /// <summary>A program without a shell or a window, with these variables and no others.</summary>
    public static ProcessStartInfo InfoOf(string file, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string> environment)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        return info;
    }

    /// <summary>Stops a program with everything it started, and waits for the end, or its files could not be deleted.</summary>
    public static async Task KillAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using var wait = new CancellationTokenSource(KillLimit);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or Win32Exception or AggregateException)
        {
            // Already gone, or it does not end: nothing more can be done from here.
        }
    }

    /// <summary>Closes its input, which ends it, and stops what does not end. Its error output has been read to the end afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended first and took the pipe with it.
        }

        using var limit = new CancellationTokenSource(_endLimit);
        try
        {
            await _process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await KillAsync(_process).ConfigureAwait(false);
        }

        _process.Dispose();
    }
}
