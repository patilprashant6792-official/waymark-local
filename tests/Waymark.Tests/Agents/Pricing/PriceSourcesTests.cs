using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;

namespace Waymark.Tests.Agents.Pricing;

/// <summary>Reading prices: from Anthropic's page as it looks today, from models.dev, and what happens when either changes its form.</summary>
public sealed class PriceSourcesTests
{
    private const string Header =
        "| Model | Base input tokens | 5m cache writes | 1h cache writes | Cache hits and refreshes | Output tokens |\n| --- | --- | --- | --- | --- | --- |\n";

    private const string Page =
        "# Pricing\n\n| Platform | Note |\n| --- | --- |\n| Claude Haiku 5.5 | $99 / MTok |\n\n## Model pricing\n\n" + Header +
        "| Claude Opus 5.6 | $4 / MTok | $5 / MTok | $8 / MTok | $0.20 / MTok<sup>2</sup> | $20 / MTok |\n" +
        "| Claude Opus 4.1 ([deprecated](/docs/en/about-claude/model-deprecations)) | $15 / MTok | $18.75 / MTok | $30 / MTok | $1.50 / MTok | $75 / MTok |\n" +
        "| Claude Haiku 5.5 (for prompts up to 100,000 tokens) | $0.10 / MTok | $0.125 / MTok | $0.20 / MTok | $0.01 / MTok | $0.50 / MTok |\n" +
        "| Claude Haiku 5.5 (for prompts over 100,000 tokens) | $0.50 / MTok | $0.625 / MTok | $1 / MTok | $0.05 / MTok | $2.50 / MTok |\n" +
        "| Claude Haiku 3.5 | $0.80 / MTok | $1 / MTok | $1.60 / MTok | $0.08 / MTok | $4 / MTok |\n\n" +
        "## Batches\n\n| Model | Batch input | Batch output |\n| --- | --- | --- |\n| Claude Opus 5.6 | $2 / MTok | $10 / MTok |\n";

    private const string Catalog =
        "{\"openai\":{\"models\":{\"x\":{\"cost\":{\"input\":1,\"output\":1,\"cache_read\":1,\"cache_write\":1}}}},\"anthropic\":{\"models\":{" +
        "\"claude-haiku-5-5\":{\"cost\":{\"input\":0.1,\"output\":0.5,\"cache_read\":0.01,\"cache_write\":0.125,\"tiers\":[{\"input\":0.5,\"output\":2.5,\"cache_read\":0.05,\"cache_write\":0.625,\"tier\":{\"type\":\"context\",\"size\":100000}}]}}," +
        "\"claude-opus-5-6-20261001\":{\"cost\":{\"input\":4,\"output\":20,\"cache_read\":0.2,\"cache_write\":5}}," +
        "\"claude-free\":{\"cost\":{\"input\":0,\"output\":0,\"cache_read\":0,\"cache_write\":0}},\"claude-none\":{}}}}";

    private static readonly ModelPrice Haiku = new("claude-haiku-5-5", new ModelRates(0.10m, 0.50m, 0.125m, 0.01m), 100_000, new ModelRates(0.50m, 2.50m, 0.625m, 0.05m));
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text, Encoding.UTF8, "text/markdown") };

    [Fact]
    public void ThePageIsReadFromItsPriceTableOnly()
    {
        var prices = AnthropicPricePage.Parse(Page);

        Assert.Equal(["claude-haiku-3-5", "claude-haiku-5-5", "claude-opus-4-1", "claude-opus-5-6"], prices.Select(price => price.Model).Order(StringComparer.Ordinal));
        Assert.Equal(Haiku, prices.Single(price => price.Model == "claude-haiku-5-5"));
        Assert.Equal(new ModelPrice("claude-opus-5-6", new ModelRates(4m, 20m, 5m, 0.20m)), prices.Single(price => price.Model == "claude-opus-5-6"));
    }

    [Fact]
    public void TheColumnsAreFoundByTheirNamesWhereverTheyStand()
    {
        const string Moved = "| Model | Output tokens | Cache hits and refreshes | 5m cache writes | Base input tokens |\r\n|---|---|---|---|---|\r\n| Claude Opus 5.6 | $20 / MTok | $0.20 / MTok | $5 / MTok | $4 / MTok |\r\n";

        Assert.Equal(new ModelRates(4m, 20m, 5m, 0.20m), Assert.Single(AnthropicPricePage.Parse(Moved)).Rates);
    }

    [Fact]
    public void APriceForALengthItCannotReadIsNoPrice()
    {
        const string Row = "| $1 / MTok | $1 / MTok | $1 / MTok | $1 / MTok | $1 / MTok |\n";
        var prices = AnthropicPricePage.Parse(Header + "| Claude Opus 5.6 " + Row + "| Claude Haiku 9.9 (short, below a million tokens) " + Row);

        Assert.Equal("claude-opus-5-6", Assert.Single(prices).Model);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# Pricing\n\nAsk sales.")]
    [InlineData(Header)]
    [InlineData(Header + "| Claude Opus 5.6 | free | $5 / MTok | $8 / MTok | $0 / MTok | $20 / MTok |\n")]
    public void APageWithoutPricesSaysSo(string page) => Assert.Contains("cannot read it", Assert.Throws<ModelPriceException>(() => AnthropicPricePage.Parse(page)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task OnlyThePageIsAskedForAndNothingIsSentWithIt()
    {
        var handler = new StubHttpHandler(_ => Text(Page));

        var prices = await new AnthropicPricePage(new StubHttpFactory(handler)).ReadAsync(_ct);

        Assert.Equal(4, prices.Count);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Get, AnthropicPricePage.Address, null), (request.Method, request.RequestUri!.ToString(), body));
        Assert.Empty(request.Headers);
    }

    [Fact]
    public async Task WhatGoesWrongIsSaidInWords()
    {
        var page = new AnthropicPricePage(new StubHttpFactory(new StubHttpHandler(_ => Text("", HttpStatusCode.NotFound), _ => throw new HttpRequestException("down"), _ => throw new TaskCanceledException())));

        Assert.Equal("Anthropic's price list answered 404.", (await Assert.ThrowsAsync<ModelPriceException>(() => page.ReadAsync(_ct))).Message);
        Assert.Equal("Anthropic's price list could not be reached.", (await Assert.ThrowsAsync<ModelPriceException>(() => page.ReadAsync(_ct))).Message);
        Assert.Equal("Anthropic's price list did not answer in time.", (await Assert.ThrowsAsync<ModelPriceException>(() => page.ReadAsync(_ct))).Message);
    }

    [Fact]
    public async Task TheCatalogIsNotSentAgainWhileItIsTheSame()
    {
        var tag = new EntityTagHeaderValue("\"v1\"");
        var handler = new StubHttpHandler(
            _ => StubHttpHandler.Json(HttpStatusCode.OK, Catalog, response => response.Headers.ETag = tag),
            _ => new HttpResponseMessage(HttpStatusCode.NotModified),
            _ => StubHttpHandler.Json(HttpStatusCode.OK, "<html>"));
        var source = new ModelsDevPrices(new StubHttpFactory(handler));

        var first = await source.ReadAsync(_ct);
        var second = await source.ReadAsync(_ct);

        Assert.Equal([Haiku, new ModelPrice("claude-opus-5-6", new ModelRates(4m, 20m, 5m, 0.2m))], first);
        Assert.Same(first, second);
        Assert.Empty(handler.Requests[0].Request.Headers.IfNoneMatch);
        Assert.Equal(tag, Assert.Single(handler.Requests[1].Request.Headers.IfNoneMatch));
        Assert.Contains("cannot read", (await Assert.ThrowsAsync<ModelPriceException>(() => source.ReadAsync(_ct))).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"anthropic\":{\"models\":[]}}")]
    public void ACatalogWithoutTheProviderSaysSo(string json) => Assert.Throws<ModelPriceException>(() => ModelsDevPrices.Parse(AgentSamples.Json(json), "anthropic"));

    [Theory]
    [InlineData("Claude Haiku 5.5", "claude-haiku-5-5")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-3-5-haiku-latest", "claude-haiku-3-5")]
    [InlineData("Claude Opus 3", "claude-opus-3")]
    [InlineData("claude-3-opus-20240229", "claude-opus-3")]
    [InlineData("claude-opus-4-0", "claude-opus-4")]
    [InlineData("anthropic/claude-opus-5.6", "claude-opus-5-6")]
    [InlineData("my-gateway-model", "my-gateway-model")]
    [InlineData(null, "")]
    public void AModelHasOneSpelling(string? name, string expected) => Assert.Equal(expected, ModelIds.Canonical(name));

    [Fact]
    public void ARequestIsBilledByItsOwnLength()
    {
        // 100,000 prompt tokens, cached ones included, are still short; one more is long, and then everything of it costs more.
        Assert.Equal(new AgentCostParts(1_000_000, 500_000, 800_000, 1_250_000), Haiku.CostOf(new AgentUsage(10_000, 1_000, 80_000, 10_000)));
        Assert.Equal(new AgentCostParts(5_000_500, 2_500_000, 4_000_000, 6_250_000), Haiku.CostOf(new AgentUsage(10_001, 1_000, 80_000, 10_000)));
        Assert.Equal(AgentCostParts.Zero, Haiku.CostOf(AgentUsage.Zero));
    }
}
