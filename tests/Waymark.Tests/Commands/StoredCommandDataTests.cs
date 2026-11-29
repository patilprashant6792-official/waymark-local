using System.Text;
using Waymark.Core.Commands;
using Waymark.Core.Security;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// What stays on disk after a command: the history keeps the command without recognised secrets, a one-time run's stored output has them
/// hidden (unless the owner keeps output raw), and a terminal's launch and approval (which must start the same command again exactly) are
/// stored encrypted while its shown command line is hidden.
/// </summary>
public sealed class StoredCommandDataTests
{
    private const string AutoOperation = "dotnet.info";

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // Secret-shaped values are built at run time, so no token-like literal sits in the repository.
    private static string Hidden(char fill) => "z" + new string(fill, 15);

    // ---- command history ----

    [Fact]
    public async Task AFinishedRunKeepsItsCommandWithoutTheSecret()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var value = Hidden('1');
        var id = (await h.Coordinator.SubmitAsync(h.Submission(AutoOperation, (_, _) => Task.FromResult(0), commandLine: "deploy --token " + value), _ct)).Run.Id;

        var ended = await h.WaitEndedAsync(id);

        Assert.Equal(CommandRunStatus.Succeeded, ended.Status);
        Assert.DoesNotContain(value, ended.CommandLine);
        Assert.StartsWith("deploy --token ", ended.CommandLine);
    }

    [Fact]
    public async Task ARunThatWaitsForApprovalShowsTheOwnerTheWholeCommand()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var value = Hidden('2');
        var id = (await h.Coordinator.SubmitAsync(h.Submission("dotnet.test", (_, _) => Task.FromResult(0), commandLine: "test --token " + value), _ct)).Run.Id;

        var waiting = await h.WaitForAsync(id, run => run.Status == CommandRunStatus.WaitingApproval);

        // The approval card reads this row: the owner must see exactly what will run.
        Assert.Contains(value, waiting.CommandLine);
        Assert.True(await h.Coordinator.DecideAsync(id, false, null, null, _ct));
        Assert.DoesNotContain(value, (await h.WaitEndedAsync(id)).CommandLine);
    }

    [Fact]
    public async Task HistoryFromBeforeIsCleanedAtStartUpAndActiveRunsAreLeftAlone()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new CommandRunStore(db.Connections, db.Writes);
        var value = Hidden('3');
        var finished = await store.CreateAsync(NewRun("run --token " + value, CommandRunStatus.Succeeded), _ct);
        await store.UpdateAsync(finished.Id, new CommandRunUpdate { EndedUtc = Now, OriginalCommand = "TOKEN=" + value }, _ct);
        var active = await store.CreateAsync(NewRun("run --token " + value, CommandRunStatus.WaitingApproval), _ct);

        Assert.Equal(1, await store.HideSecretsInFinishedAsync(_ct));
        Assert.Equal(0, await store.HideSecretsInFinishedAsync(_ct));

        var cleaned = (await store.GetAsync(finished.Id, _ct))!;
        Assert.DoesNotContain(value, cleaned.CommandLine);
        Assert.DoesNotContain(value, cleaned.OriginalCommand);
        Assert.Contains(value, (await store.GetAsync(active.Id, _ct))!.CommandLine);
    }

    // ---- stored output of a one-time run ----

    [Fact]
    public async Task TheStoredOutputOfAOneTimeRunHasSecretsHidden()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var value = Hidden('4');
        var id = (await h.Coordinator.SubmitAsync(h.Submission(AutoOperation, (write, _) =>
        {
            write("TOKEN=" + value + "\nall good\n");
            return Task.FromResult(0);
        }), _ct)).Run.Id;

        var ended = await h.WaitEndedAsync(id);

        var stored = await File.ReadAllTextAsync(ended.OutputPath!, _ct);
        Assert.DoesNotContain(value, stored);
        Assert.Contains("TOKEN=" + SensitiveDataScanner.Marker("env-secret"), stored);
        Assert.Contains("all good", stored);
        Assert.Equal(Encoding.UTF8.GetByteCount(stored), ended.OutputBytes);
    }

    [Fact]
    public async Task TheOwnerCanKeepTheStoredOutputRaw()
    {
        await using var h = await CommandHarness.CreateAsync(_ct, keepRawOutput: true);
        var value = Hidden('5');
        var id = (await h.Coordinator.SubmitAsync(h.Submission(AutoOperation, (write, _) =>
        {
            write("TOKEN=" + value + "\n");
            return Task.FromResult(0);
        }), _ct)).Run.Id;

        var ended = await h.WaitEndedAsync(id);

        Assert.Contains(value, await File.ReadAllTextAsync(ended.OutputPath!, _ct));
    }

    // ---- terminals ----

    [Fact]
    public async Task ATerminalsApprovalAndLaunchAreStoredEncryptedAndReadBackExactly()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new TerminalStore(db.Connections, db.Writes, new ReversibleProtector());
        var value = Hidden('6');
        var terminal = await store.CreateAsync(new NewTerminal(null, "system", "web", "/tmp", Now), _ct);
        var approval = new TerminalApproval("shell.run", "run --token " + value, "/tmp", null, "{}", Now);
        var launch = Launch("run --token " + value);

        await store.UpdateAsync(terminal.Id, new TerminalUpdate { Approval = approval, Launch = launch, CommandLine = "run --token " + value }, _ct);

        var read = (await store.GetAsync(terminal.Id, _ct))!;
        Assert.Equal(approval, read.Approval);
        Assert.Equal(launch.CommandLine, read.Launch!.CommandLine);
        Assert.Equal(launch.Script, read.Launch.Script);
        Assert.DoesNotContain(value, read.CommandLine);

        var raw = await db.ScalarTextAsync($"SELECT approved_json || launch_json || command_line FROM terminals WHERE id = {terminal.Id}", _ct);
        Assert.DoesNotContain(value, raw);
        Assert.StartsWith("dp1:", await db.ScalarTextAsync($"SELECT approved_json FROM terminals WHERE id = {terminal.Id}", _ct));
    }

    [Fact]
    public async Task TerminalsSavedBeforeEncryptionAreEncryptedAtStartUp()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var value = Hidden('7');
        var plainStore = new TerminalStore(db.Connections, db.Writes);
        var terminal = await plainStore.CreateAsync(new NewTerminal(null, "system", "old", "/tmp", Now), _ct);
        var approval = new TerminalApproval("shell.run", "run --token " + value, "/tmp", null, "{}", Now);
        var launch = Launch("run --token " + value);
        await plainStore.UpdateAsync(terminal.Id, new TerminalUpdate { Approval = approval, Launch = launch }, _ct);
        await db.ExecuteAsync($"UPDATE terminals SET command_line = 'run --token {value}' WHERE id = {terminal.Id}", _ct);
        Assert.Contains(value, await db.ScalarTextAsync($"SELECT launch_json FROM terminals WHERE id = {terminal.Id}", _ct));

        var store = new TerminalStore(db.Connections, db.Writes, new ReversibleProtector());
        Assert.Equal(1, await store.ProtectStoredAsync(_ct));
        Assert.Equal(0, await store.ProtectStoredAsync(_ct));

        var raw = await db.ScalarTextAsync($"SELECT approved_json || launch_json || command_line FROM terminals WHERE id = {terminal.Id}", _ct);
        Assert.DoesNotContain(value, raw);
        var read = (await store.GetAsync(terminal.Id, _ct))!;
        Assert.Equal(approval, read.Approval);
        Assert.Equal(launch.Script, read.Launch!.Script);
    }

    [Fact]
    public async Task WithoutAKeyOnlyTheShownCommandLineIsCleaned()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var value = Hidden('8');
        var store = new TerminalStore(db.Connections, db.Writes);
        var terminal = await store.CreateAsync(new NewTerminal(null, "system", "old", "/tmp", Now), _ct);
        await store.UpdateAsync(terminal.Id, new TerminalUpdate { Launch = Launch("run") }, _ct);
        await db.ExecuteAsync($"UPDATE terminals SET command_line = 'run --token {value}' WHERE id = {terminal.Id}", _ct);

        Assert.Equal(1, await store.ProtectStoredAsync(_ct));

        Assert.DoesNotContain(value, await db.ScalarTextAsync($"SELECT command_line FROM terminals WHERE id = {terminal.Id}", _ct));
        Assert.DoesNotContain("dp1:", await db.ScalarTextAsync($"SELECT launch_json FROM terminals WHERE id = {terminal.Id}", _ct));
    }

    [Fact]
    public async Task AnOlderPlainApprovalIsStillReadAndAnUnreadableOneCountsAsMissing()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var plainStore = new TerminalStore(db.Connections, db.Writes);
        var terminal = await plainStore.CreateAsync(new NewTerminal(null, "system", "web", "/tmp", Now), _ct);
        var approval = new TerminalApproval("shell.run", "run", "/tmp", null, "{}", Now);
        await plainStore.UpdateAsync(terminal.Id, new TerminalUpdate { Approval = approval }, _ct);

        var protectedStore = new TerminalStore(db.Connections, db.Writes, new ReversibleProtector());
        Assert.Equal(approval, (await protectedStore.GetAsync(terminal.Id, _ct))!.Approval);

        await protectedStore.UpdateAsync(terminal.Id, new TerminalUpdate { Approval = approval }, _ct);
        var lostKeys = new TerminalStore(db.Connections, db.Writes, new BrokenProtector());
        Assert.Null((await lostKeys.GetAsync(terminal.Id, _ct))!.Approval);
    }

    // ---- stored logs of terminal runs, and the database journal ----

    [Fact]
    public async Task OnlyTheLogsOfEndedTerminalRunsAreListedForCleaning()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new CommandRunStore(db.Connections, db.Writes);
        var terminal = await new TerminalStore(db.Connections, db.Writes).CreateAsync(new NewTerminal(null, "system", "web", "/tmp", Now), _ct);
        var recent = await EndedAsync(store, NewRun("a", CommandRunStatus.Succeeded) with { TerminalId = terminal.Id }, Now, "/runs/run-a.log");
        await EndedAsync(store, NewRun("b", CommandRunStatus.Failed) with { TerminalId = terminal.Id }, Now.AddDays(-2), "/runs/run-b.log");
        await EndedAsync(store, NewRun("c", CommandRunStatus.Succeeded), Now, "/runs/run-c.log");
        var running = await store.CreateAsync(NewRun("d", CommandRunStatus.Running) with { TerminalId = terminal.Id }, _ct);
        await store.UpdateAsync(running.Id, new CommandRunUpdate { OutputPath = "/runs/run-d.log" }, _ct);

        Assert.Equal(["/runs/run-a.log", "/runs/run-b.log"], await store.ListEndedTerminalLogsAsync(null, _ct));
        Assert.Equal(["/runs/run-a.log"], await store.ListEndedTerminalLogsAsync(Now.AddDays(-1), _ct));
        Assert.NotNull(recent);
    }

    [Fact]
    public async Task EmptyingTheJournalLeavesNoOlderRowVersionInIt()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new CommandRunStore(db.Connections, db.Writes);
        var value = Hidden('9');
        var run = await store.CreateAsync(NewRun("run --token " + value, CommandRunStatus.Succeeded), _ct);
        await store.UpdateAsync(run.Id, new CommandRunUpdate { EndedUtc = Now }, _ct);
        await store.HideSecretsInFinishedAsync(_ct);
        var journal = db.Options.DatabasePath + "-wal";
        Assert.True(new FileInfo(journal).Length > 0);

        Assert.True(await store.EmptyJournalAsync(_ct));

        Assert.Equal(0, new FileInfo(journal).Length);
        Assert.DoesNotContain(value, await ReadSharedAsync(db.Options.DatabasePath));
    }

    // SQLite keeps the file open; Windows lets another reader in only when that reader also allows writers.
    private async Task<string> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, _ct);
        return Encoding.Latin1.GetString(buffer.ToArray());
    }

    private async Task<CommandRun> EndedAsync(CommandRunStore store, NewCommandRun run, DateTimeOffset ended, string outputPath)
    {
        var created = await store.CreateAsync(run, _ct);
        await store.UpdateAsync(created.Id, new CommandRunUpdate { EndedUtc = ended, OutputPath = outputPath }, _ct);
        return created;
    }

    private static NewCommandRun NewRun(string commandLine, CommandRunStatus status) =>
        new(null, "system", CommandTier.Shell, "shell.run", "bash", commandLine, "/tmp", "test", status, "claude", null, [], Now);

    private static TerminalLaunchSpec Launch(string commandLine) =>
        new(CommandTier.Shell, "shell.run", commandLine, "/tmp", "test", null, null, [], null, [], "bash", commandLine, [], [], [], null, 60, null);

    /// <summary>Stands in for Data Protection: reversible, and clearly not the plain text.</summary>
    private sealed class ReversibleProtector : IFieldProtector
    {
        public string Protect(string plaintext) => "p" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string protectedText) =>
            protectedText.StartsWith('p') ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[1..])) : null;
    }

    /// <summary>A key ring that was lost: nothing can be opened.</summary>
    private sealed class BrokenProtector : IFieldProtector
    {
        public string Protect(string plaintext) => "p" + plaintext;

        public string? Unprotect(string protectedText) => null;
    }
}
