using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Languages.TypeScript;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// Vue and Svelte components: the scripts are indexed in their own lines, every top-level name is public, and the markup is a template member whose
/// calls are its handlers and expressions, on the lines where they are written.
/// </summary>
public sealed class SfcIndexerTests : IDisposable
{
    private const string ScriptSetup = """
        <template>
          <ul>
            <li v-for="u in users" @click="select(u)">{{ format(u.name) }}</li>
          </ul>
          <button @click="reload">Reload</button>
        </template>

        <script setup lang="ts">
        import { format } from './fmt'
        const props = defineProps<{ users: string[] }>()
        function select(u: string) {
          emit('pick', u)
        }
        async function reload() {
          await fetchUsers()
        }
        </script>

        <style scoped>
        .a { color: red; }
        </style>

        """;

    private const string OptionsApi = """
        <template>
          <button @click="save">Save</button>
        </template>
        <script>
        export default {
          name: 'SaveButton',
          methods: {
            save() { this.persist() },
            persist() {}
          },
          computed: {
            label() { return 'x' }
          }
        }
        </script>

        """;

    private const string Svelte = """
        <script lang="ts">
          let { items } = $props();
          let count = $state(0);
          function increment() {
            count += 1;
          }
        </script>

        <button on:click={increment}>{count}</button>
        {#each items as item}
          <p>{describe(item)}</p>
        {/each}

        <style>
          p { color: red; }
        </style>

        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task AScriptSetupComponentKeepsItsFunctionsInTheirLines()
    {
        var file = await IndexAsync("src/components/UserList.vue", ScriptSetup);

        Assert.Equal(CodeLanguage.TypeScript, file.Language);
        Assert.Equal(CodeFileClassification.Component, file.Classification);
        var select = Member(file, "select");
        Assert.Equal((11, 13), (select.StartLine, select.EndLine));
        Assert.Contains("public", select.Modifiers!.Split(' '));
        Assert.Contains(file.Usings, import => import.Contains("./fmt", StringComparison.Ordinal));
        Assert.Equal("reload", Assert.Single(file.CallSites, site => site.CalleeName == "fetchUsers").CallerMember);
    }

    [Fact]
    public async Task TheTemplateIsAMemberWhoseCallsAreItsHandlersAndExpressions()
    {
        var file = await IndexAsync("src/components/UserList.vue", ScriptSetup);

        var template = Member(file, "template");
        Assert.Equal((1, 6), (template.StartLine, template.EndLine));
        var select = Assert.Single(file.CallSites, site => site.CalleeName == "select");
        Assert.Equal(("template", 3), (select.CallerMember, select.Line));
        Assert.Equal(3, Assert.Single(file.CallSites, site => site.CalleeName == "format").Line);
        Assert.Equal(5, Assert.Single(file.CallSites, site => site.CalleeName == "reload").Line);
    }

    [Fact]
    public async Task AnOptionsObjectIsANamespaceNamedAfterTheComponent()
    {
        var file = await IndexAsync("src/components/save-button.vue", OptionsApi);

        Assert.Equal(CodeLanguage.JavaScript, file.Language);
        var index = file.Types.ToList().FindIndex(type => type.Name == "SaveButton");
        Assert.True(index >= 0);
        Assert.Equal(CodeTypeKind.Namespace, file.Types[index].Kind);
        Assert.Equal(index, Member(file, "save").TypeIndex);
        Assert.Equal(index, Member(file, "persist").TypeIndex);
        Assert.Equal(index, Member(file, "label").TypeIndex);
        Assert.Equal("template", Assert.Single(file.CallSites, site => site.CalleeName == "save").CallerMember);
    }

    [Fact]
    public async Task ASvelteComponentHasItsMarkupAsATemplateAndNoRuneCalls()
    {
        var file = await IndexAsync("src/lib/Counter.svelte", Svelte);

        Assert.Equal((4, 6), (Member(file, "increment").StartLine, Member(file, "increment").EndLine));
        var template = Member(file, "template");
        Assert.Equal((9, 12), (template.StartLine, template.EndLine));
        var increment = Assert.Single(file.CallSites, site => site.CalleeName == "increment");
        Assert.Equal(("template", 9), (increment.CallerMember, increment.Line));
        Assert.Equal(11, Assert.Single(file.CallSites, site => site.CalleeName == "describe").Line);
        Assert.DoesNotContain(file.CallSites, site => site.CalleeName.StartsWith('$'));
    }

    [Fact]
    public async Task BrokenMarkupNeverCostsTheScriptItsMembers()
    {
        const string broken = """
            <template>
              <p @click="() => {">{{ ) }}</p>
            </template>
            <script setup>
            function kept() {}
            </script>

            """;
        var file = await IndexAsync("src/Broken.vue", broken);

        Assert.Equal(5, Member(file, "kept").StartLine);
    }

    private static CodeMemberEntry Member(CodeFileIndex file, string name) => Assert.Single(file.Members, member => member.Name == name);

    private async Task<CodeFileIndex> IndexAsync(string relativePath, string text)
    {
        var absolutePath = _temp.Write(relativePath, text);
        var indexer = new SfcIndexer(new CodeIndexLimits(1_000_000, 20_000, 50_000), NullLogger<SfcIndexer>.Instance);
        var result = await indexer.IndexFileAsync(absolutePath, relativePath, null, _ct);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return result.File!;
    }
}
