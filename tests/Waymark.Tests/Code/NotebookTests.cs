using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Code.Notebooks;
using Waymark.Languages.Python;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// A notebook is read as its cells in the lines of the file: code lines hold the code, markdown lines start with '# ', each cell opens with a '# %%'
/// line and outputs are never shown. Edits stay inside a cell and leave a valid notebook whose outputs keep their bytes.
/// </summary>
public sealed class NotebookTests : IDisposable
{
    // Laid out the way Jupyter writes notebooks (indent 1, one source line per JSON line). The line numbers in the tests are lines of this text.
    private const string Notebook = """
        {
         "cells": [
          {
           "cell_type": "markdown",
           "metadata": {},
           "source": [
            "# Title\n",
            "Some text"
           ]
          },
          {
           "cell_type": "code",
           "execution_count": 1,
           "metadata": {},
           "outputs": [
            {
             "name": "stdout",
             "output_type": "stream",
             "text": [
              "printed output\n"
             ]
            }
           ],
           "source": [
            "%matplotlib inline\n",
            "def train(df):\n",
            "    return fit(df)\n",
            "\n",
            "train(data)"
           ]
          }
         ],
         "metadata": {
          "kernelspec": {
           "display_name": "Python 3",
           "language": "python",
           "name": "python3"
          }
         },
         "nbformat": 4,
         "nbformat_minor": 5
        }

        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TheViewHasTheCellsInTheLinesOfTheFile()
    {
        var view = Parse(Notebook);

        Assert.True(view.IsAligned);
        Assert.True(view.IsPython);
        Assert.Equal(SourceTextReader.CountLines(Notebook), view.Lines.Count);
        Assert.Equal("# %% [markdown] cell 1", Line(view, 6));
        Assert.Equal("# # Title", Line(view, 7));
        Assert.Equal("# Some text", Line(view, 8));
        Assert.Equal("# %% [code] cell 2", Line(view, 24));
        Assert.Equal("def train(df):", Line(view, 26));
        Assert.Equal("    return fit(df)", Line(view, 27));
        Assert.Equal(string.Empty, Line(view, 20));
        Assert.DoesNotContain("printed output", view.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheParserSkipsIPythonLines()
    {
        var parse = Parse(Notebook).ParseText().Split('\n');

        Assert.Equal(string.Empty, parse[24]);
        Assert.Equal("def train(df):", parse[25]);
        Assert.Equal(string.Empty, parse[6]);
    }

    [Fact]
    public async Task TheIndexerFindsTheCodeInItsLines()
    {
        var absolutePath = _temp.Write("notebooks/analysis.ipynb", Notebook);
        var indexer = new NotebookIndexer(new CodeIndexLimits(1_000_000, 20_000, 50_000), NullLogger<NotebookIndexer>.Instance);

        var result = await indexer.IndexFileAsync(absolutePath, "notebooks/analysis.ipynb", null, _ct);

        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        var file = result.File!;
        Assert.Equal(CodeFileClassification.Notebook, file.Classification);
        var train = Assert.Single(file.Members, member => member.Name == "train");
        Assert.Equal((26, 27), (train.StartLine, train.EndLine));
        Assert.Equal(27, Assert.Single(file.CallSites, site => site.CalleeName == "fit").Line);
        Assert.Equal(29, Assert.Single(file.CallSites, site => site.CalleeName == "train").Line);
    }

    [Fact]
    public void AnEditChangesOnlyTheSourceOfItsCell()
    {
        var raw = Encoding.UTF8.GetBytes(Notebook);
        var view = Parse(Notebook);

        var edited = view.ApplyEdits(raw, [
            new NotebookEdit(NotebookEditKind.Replace, 27, 27, ["    return fit(df, epochs=3)"]),
            new NotebookEdit(NotebookEditKind.Insert, 24, 24, ["import pandas as pd"]),
            new NotebookEdit(NotebookEditKind.Replace, 7, 7, ["# # New title"]),
        ]);

        var after = NotebookView.TryParse(edited)!;
        Assert.True(after.IsAligned);
        Assert.Equal("import pandas as pd", Line(after, 25));
        Assert.Equal("    return fit(df, epochs=3)", Line(after, 28));
        Assert.Equal("# # New title", Line(after, 7));
        Assert.Contains("\"printed output\\n\"", Encoding.UTF8.GetString(edited), StringComparison.Ordinal);
        Assert.Equal("# New title", after.Cells[0].Source[0]);
    }

    [Fact]
    public void AnEditOutsideACellIsRefused()
    {
        var view = Parse(Notebook);

        var error = Assert.Throws<NotebookEditException>(() =>
            view.ApplyEdits(Encoding.UTF8.GetBytes(Notebook), [new NotebookEdit(NotebookEditKind.Replace, 20, 20, ["x = 1"])]));
        Assert.Contains("one cell", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACompactNotebookIsNotReadAsCells()
    {
        var view = Parse("{\"cells\":[{\"cell_type\":\"code\",\"source\":[\"a = 1\\n\",\"b = 2\"]}],\"metadata\":{}}");

        Assert.False(view.IsAligned);
        Assert.NotNull(view.Problem);
    }

    [Fact]
    public void JsonThatIsNotANotebookIsNull() =>
        Assert.Null(NotebookView.TryParse(Encoding.UTF8.GetBytes("{\"name\": \"x\"}")));

    [Fact]
    public void BinaryOutputsAreLeftOutOfTheSecretScan()
    {
        const string notebook = """
            {"cells":[{"cell_type":"code","metadata":{},"outputs":[
              {"output_type":"display_data","metadata":{},"data":{"image/png":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==","image/svg+xml":["<svg/>"],"text/plain":["Figure 1 & more"]}},
              {"output_type":"stream","name":"stdout","text":["kept stdout\n"]}],"source":["x = 1"]},
             {"cell_type":"markdown","metadata":{},"attachments":{"a.png":{"image/png":"QUJD"}},"source":["![a](attachment:a.png)"]}],
             "metadata":{},"nbformat":4,"nbformat_minor":5}
            """;

        var scanned = NotebookView.WithoutBinaryPayloads(notebook);

        Assert.DoesNotContain("image/png", scanned, StringComparison.Ordinal);
        Assert.DoesNotContain("iVBORw0KGgo", scanned, StringComparison.Ordinal);
        Assert.Contains("<svg/>", scanned, StringComparison.Ordinal);
        Assert.Contains("Figure 1 & more", scanned, StringComparison.Ordinal);
        Assert.Contains("kept stdout", scanned, StringComparison.Ordinal);
        Assert.Contains("x = 1", scanned, StringComparison.Ordinal);
        Assert.Equal("not json", NotebookView.WithoutBinaryPayloads("not json"));
    }

    private static NotebookView Parse(string text) => NotebookView.TryParse(Encoding.UTF8.GetBytes(text))!;

    private static string Line(NotebookView view, int line) => view.Lines[line - 1];
}
