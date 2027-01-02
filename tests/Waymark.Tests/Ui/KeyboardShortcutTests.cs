using Jint;

namespace Waymark.Tests.Ui;

/// <summary>The one-key shortcuts of the admin pages. The shipped waymark.js itself runs here, against a page that holds only what a test puts on it.</summary>
public sealed class KeyboardShortcutTests
{
    // What the script touches while it loads, and a page whose elements write down what is done to them.
    private const string Page = """
        const done = [];
        const keys = [];
        const parts = {};
        const window = { addEventListener() { } };
        const document = {
            documentElement: { dataset: {} },
            dialog: null,
            addEventListener(name, handler) { if (name === 'keydown') { keys.push(handler); } },
            getElementById(id) { return parts[id] || null; },
            querySelector(selector) { return selector === '.mud-dialog' ? this.dialog : null; }
        };
        function put(id, hidden) {
            parts[id] = { hidden: hidden, click() { done.push('click ' + id); }, focus() { done.push('focus ' + id); } };
        }
        function press(key, more) {
            const event = Object.assign({ key: key, target: { tagName: 'BODY' }, preventDefault() { done.push('kept'); } }, more);
            keys.forEach(handler => handler(event));
            return done.join(', ');
        }
        """;

    private const string WallList = "put('wm-wall-tray'); put('wm-wall-bell');";
    private const string Approvals = "put('wm-appr-tray'); put('wm-approvals-bell');";
    private const string ClosedWall = "kept, click wm-wall-bell, focus wm-wall-bell";
    private const string ClosedApprovals = "kept, click wm-approvals-bell, focus wm-approvals-bell";

    private static readonly string Script = File.ReadAllText(Path.Combine(Root(), "src", "Waymark.Host", "wwwroot", "waymark.js"));

    [Fact]
    public void EscClosesTheListOfTheMegaphoneAndGivesItTheFocus() => Assert.Equal(ClosedWall, Press(WallList, "Escape"));

    // Each of these closed the list while Esc did not.
    [Theory]
    [InlineData("x")]
    [InlineData("ArrowDown")]
    [InlineData("Enter")]
    [InlineData("Tab")]
    public void AKeyWithoutAShortcutLeavesTheListOpen(string key) => Assert.Equal(string.Empty, Press(WallList, key));

    [Fact]
    public void WOpensAndClosesTheList() => Assert.Equal("kept, click wm-wall-bell", Press(WallList, "w"));

    [Fact]
    public void EscClosesTheApprovals() => Assert.Equal(ClosedApprovals, Press(Approvals, "Escape"));

    [Fact]
    public void EscClosesOneThingAtATimeTheApprovalsFirst() => Assert.Equal(ClosedApprovals, Press(Approvals + WallList, "Escape"));

    [Fact]
    public void EscHidesTheShortcutsBeforeAnythingElse()
    {
        var engine = Open("put('wm-shortcuts', false);" + Approvals + WallList);

        Assert.Equal(string.Empty, engine.Evaluate("press('Escape')").AsString());
        Assert.True(engine.Evaluate("parts['wm-shortcuts'].hidden").AsBoolean());
        Assert.Equal(ClosedApprovals, engine.Evaluate("press('Escape')").AsString());
    }

    [Fact]
    public void HiddenShortcutsDoNotHoldEscBack() => Assert.Equal(ClosedWall, Press("put('wm-shortcuts', true);" + WallList, "Escape"));

    [Theory]
    [InlineData("")]
    [InlineData("put('wm-wall-tray');")]
    [InlineData("put('wm-appr-tray');")]
    public void EscDoesNothingWhereThereIsNothingToClose(string page) => Assert.Equal(string.Empty, Press(page, "Escape"));

    [Theory]
    [InlineData("{ target: { tagName: 'TEXTAREA' } }")]
    [InlineData("{ target: { tagName: 'DIV', isContentEditable: true } }")]
    [InlineData("{ ctrlKey: true }")]
    [InlineData("{ metaKey: true }")]
    [InlineData("{ altKey: true }")]
    public void EscWhileTypingOrWithAnotherKeyIsNotOurs(string more) => Assert.Equal(string.Empty, Press(WallList, "Escape", more));

    [Fact]
    public void AnOpenDialogKeepsItsKeys() => Assert.Equal(string.Empty, Press(WallList + "document.dialog = {};", "Escape"));

    private static string Press(string page, string key, string more = "{}") => Open(page).Evaluate($"press('{key}', {more})").AsString();

    private static Engine Open(string page)
    {
        var engine = new Engine();
        engine.Execute(Page);
        engine.Execute(Script);
        engine.Execute(page);
        return engine;
    }

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Waymark.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The tests do not run inside the repository.");
    }
}
