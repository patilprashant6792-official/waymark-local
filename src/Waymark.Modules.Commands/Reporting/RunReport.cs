using System.Globalization;
using Waymark.Core.Commands;
using Waymark.Core.Text;
using Waymark.Core.Tools;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Modules.Commands.Reporting;

/// <summary>
/// What Claude reads after a command: the state first (running, waiting, succeeded, failed), then the compiler errors and failed tests found in
/// the output, then only as many of the last lines as <see cref="ReportLimits"/> allows. Never the whole output: it stays one call away
/// (cmd_output), so a build that prints thousands of lines costs a short answer.
/// </summary>
public static class RunReport
{
    private const int MaxErrors = 40;
    private const int MaxWarnings = 15;

    public static string Build(CommandRun run, string plainOutput, string? workspaceRoot, DateTimeOffset now, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(run);
        var output = new OutputBudget(maxChars);
        output.TryAppendLine(Header(run, now));
        foreach (var line in ReportLines.About(run, workspaceRoot))
        {
            output.TryAppendLine(line);
        }

        if (!string.IsNullOrWhiteSpace(run.Note))
        {
            output.TryAppendLine($"note: {run.Note}");
        }

        if (run.Status == CommandRunStatus.WaitingApproval)
        {
            AppendWaiting(output, run);
        }
        else if (run.Status.IsActive())
        {
            output.TryAppendLine();
            output.TryAppendLine("The command is still going. cmd_wait(runId) waits for it; cmd_output(runId) reads what it printed; cmd_stop(runId) ends it.");
            AppendTail(output, ReportLines.WithoutScriptEcho(plainOutput), ReportLimits.TailWhileRunning, "last output so far");
        }
        else
        {
            AppendFinished(output, run, ReportLines.WithoutFooter(ReportLines.WithoutScriptEcho(plainOutput)), workspaceRoot);
        }

        return output.Build().TrimEnd();
    }

    private static string Header(CommandRun run, DateTimeOffset now)
    {
        var id = run.Id.ToString(CultureInfo.InvariantCulture);
        var duration = Duration(run);
        return run.Status switch
        {
            CommandRunStatus.Succeeded => $"✅ Run #{id} {run.Operation} succeeded (exit code {run.ExitCode ?? 0}){duration}",
            CommandRunStatus.Failed => run.ExitCode is { } code ? $"❌ Run #{id} {run.Operation} failed (exit code {code}){duration}" : $"❌ Run #{id} {run.Operation} failed{duration}",
            CommandRunStatus.TimedOut => $"⏱ Run #{id} {run.Operation} timed out{duration}",
            CommandRunStatus.Cancelled => $"🛑 Run #{id} {run.Operation} was stopped{duration}",
            CommandRunStatus.Denied => $"⛔ Run #{id} {run.Operation} was not allowed",
            CommandRunStatus.WaitingApproval => $"⏳ Run #{id} {run.Operation} waits for the owner's approval ({Ago(now - run.RequestedUtc)})",
            CommandRunStatus.Queued => $"⏳ Run #{id} {run.Operation} is queued behind another command in this workspace",
            _ => $"🔄 Run #{id} {run.Operation} is running ({Ago(now - (run.StartedUtc ?? run.RequestedUtc))})",
        };
    }

    private static void AppendWaiting(OutputBudget output, CommandRun run)
    {
        output.TryAppendLine();
        output.TryAppendLine("Nothing has run. The owner decides in the Waymark admin UI (the approvals bell in the header, on every page); you cannot approve it yourself.");
        if (!string.IsNullOrWhiteSpace(run.AskReason))
        {
            output.TryAppendLine($"Why it asks: {run.AskReason.Replace('\n', ' ')}");
        }

        if (run.Risks.Count > 0)
        {
            output.TryAppendLine($"Flagged: {string.Join("; ", run.Risks)}");
        }

        output.TryAppendLine("cmd_wait(runId) waits for the decision; cmd_stop(runId) withdraws the request.");
    }

    private static void AppendFinished(OutputBudget output, CommandRun run, string plainOutput, string? workspaceRoot)
    {
        var failed = run.Status != CommandRunStatus.Succeeded;
        if (run.Status == CommandRunStatus.Denied)
        {
            return;
        }

        IReadOnlyList<BuildDiagnostic> diagnostics = workspaceRoot is null
            ? Array.Empty<BuildDiagnostic>()
            : run.Operation.StartsWith("dotnet.", StringComparison.Ordinal) || run.Operation.StartsWith("node.", StringComparison.Ordinal)
                ? DiagnosticsParser.ParseBuild(plainOutput, workspaceRoot)
                : run.Operation.StartsWith("python.", StringComparison.Ordinal)
                    ? DiagnosticsParser.ParsePython(plainOutput, workspaceRoot)
                    : run.Operation.StartsWith("java.", StringComparison.Ordinal)
                        ? DiagnosticsParser.ParseJava(plainOutput, workspaceRoot, run.WorkingDirectory)
                        : Array.Empty<BuildDiagnostic>();
        var errors = diagnostics.Where(d => d.IsError).ToList();
        var warnings = diagnostics.Where(d => !d.IsError).ToList();
        if (errors.Count > 0)
        {
            output.TryAppendLine();
            output.TryAppendLine($"errors ({errors.Count}):");
            foreach (var error in errors.Take(MaxErrors))
            {
                output.TryAppendLine("  " + Describe(error));
            }

            if (errors.Count > MaxErrors)
            {
                output.TryAppendLine($"  ... and {errors.Count - MaxErrors} more (cmd_output(runId, grep=\"error\"))");
            }

            if (run.Operation.StartsWith("java.", StringComparison.Ordinal) && DiagnosticsParser.JavaCascadeHint(diagnostics) is { } hint)
            {
                output.TryAppendLine("  hint: " + hint);
            }
        }

        if (warnings.Count > 0)
        {
            output.TryAppendLine();
            output.TryAppendLine($"warnings ({warnings.Count}):");
            foreach (var warning in warnings.Take(MaxWarnings))
            {
                output.TryAppendLine("  " + Describe(warning));
            }

            if (warnings.Count > MaxWarnings)
            {
                output.TryAppendLine($"  ... and {warnings.Count - MaxWarnings} more (cmd_output(runId, grep=\"warning\"))");
            }
        }

        var tests = run.Operation switch
        {
            "dotnet.test" => DiagnosticsParser.ParseTests(plainOutput),
            "python.test" => DiagnosticsParser.ParsePytest(plainOutput),
            "node.test" => DiagnosticsParser.ParseNodeTests(plainOutput),
            "java.test" => JavaTestReports.Read(run.WorkingDirectory, run.StartedUtc, JavaTestReports.AsksForIntegration(run.CommandLine)) ?? DiagnosticsParser.ParseJavaTests(plainOutput),
            _ => null,
        };
        if (tests is not null)
        {
            output.TryAppendLine();
            output.TryAppendLine($"tests: {tests.Passed} passed, {tests.Failed} failed, {tests.Skipped} skipped, {tests.Total} total");
            foreach (var note in tests.Notes)
            {
                output.TryAppendLine($"  {note}");
            }

            foreach (var name in tests.FailedTests)
            {
                output.TryAppendLine($"  failed: {name}");
            }
        }

        var cut = AppendTail(output, plainOutput, TailLines(run, failed, diagnostics.Count > 0 || tests is not null), "end of the output");
        if (NextStep(run, errors.Count, cut) is { } next)
        {
            output.TryAppendLine();
            output.TryAppendLine(next);
        }
    }

    // One line on how to get more, only when something was left out: a run that showed all of its output needs no pointer to the rest.
    private static string? NextStep(CommandRun run, int errorCount, bool outputCut)
    {
        var more = outputCut ? string.Create(CultureInfo.InvariantCulture, $"More: cmd_output(runId={run.Id}) with lines, fromLine or grep.") : null;
        if (run.Status != CommandRunStatus.Succeeded && errorCount > 0)
        {
            const string FixFirst = "Fix the errors above, then run the same action again.";
            return more is null ? FixFirst : $"{FixFirst} {more}";
        }

        return more;
    }

    /// <summary>
    /// Minimal by default: a failure shows a short tail under its parsed errors and failed tests; a success with a parsed summary (test totals,
    /// findings) shows no raw output at all; a success without one shows the last few lines, more when the output is what was asked for.
    /// </summary>
    internal static int TailLines(CommandRun run, bool failed, bool hasParsedSummary) =>
        failed ? ReportLimits.TailOnFailure
        : hasParsedSummary ? 0
        : OutputIsTheAnswer(run) ? ReportLimits.TailWhenOutputIsTheAnswer
        : ReportLimits.TailOnSuccess;

    // A shell script, and every operation that changes nothing (git status, diff and log, info, list, ports): what it prints is the result.
    private static bool OutputIsTheAnswer(CommandRun run) =>
        run.Tier == CommandTier.Shell || (CommandCatalog.TryGet(run.Operation, out var info) && info is { Mutating: false });

    /// <summary>
    /// Appends the last <paramref name="lines"/> lines of the output, each cut to the report's line width; true when lines before them were left
    /// out. With zero lines nothing is appended: the parsed summary above already answers, and the return value says whether there is output to read.
    /// </summary>
    private static bool AppendTail(OutputBudget output, string plainOutput, int lines, string label)
    {
        var all = plainOutput.Split('\n').Select(l => l.TrimEnd('\r', ' ')).ToList();
        while (all.Count > 0 && all[^1].Length == 0)
        {
            all.RemoveAt(all.Count - 1);
        }

        if (lines <= 0)
        {
            return all.Count > 0;
        }

        if (all.Count == 0)
        {
            output.TryAppendLine();
            output.TryAppendLine("(no output yet)");
            return false;
        }

        var tail = all.Skip(Math.Max(0, all.Count - lines)).ToList();
        output.TryAppendLine();
        output.TryAppendLine(tail.Count == all.Count ? $"{label} ({all.Count} lines):" : $"{label} ({tail.Count} of {all.Count} lines):");
        foreach (var line in tail)
        {
            output.TryAppendLine("  " + Cut(line));
        }

        return tail.Count < all.Count;
    }

    private static string Describe(BuildDiagnostic d)
    {
        var where = d.File is null ? string.Empty : d.Line > 0 ? $"{d.File}({d.Line}): " : $"{d.File}: ";
        return $"{where}{d.Code} {Cut(d.Message)}";
    }

    private static string Cut(string text) => LineCut.Head(text, ReportLimits.LineChars);

    private static string Duration(CommandRun run) =>
        run.StartedUtc is { } start && run.EndedUtc is { } end
            ? string.Create(CultureInfo.InvariantCulture, $" in {(end - start).TotalSeconds:0.0}s")
            : string.Empty;

    private static string Ago(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes} min {span.Seconds}s ago")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalSeconds}s ago");
    }
}
