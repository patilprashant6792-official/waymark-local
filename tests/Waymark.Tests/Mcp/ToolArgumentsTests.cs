using System.Text.Json;
using Waymark.Host.Mcp;

namespace Waymark.Tests.Mcp;

public sealed class ToolArgumentsTests
{
    private const string Schema =
        "{\"properties\":{\"list\":{\"type\":[\"array\",\"null\"]},\"id\":{\"type\":[\"integer\",\"null\"]},\"on\":{\"type\":\"boolean\"},\"share\":{\"type\":\"number\"},\"text\":{\"type\":\"string\"},\"either\":{\"type\":[\"string\",\"array\"]},\"any\":{}}}";

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static string After(string name, string sent)
    {
        var arguments = new Dictionary<string, JsonElement> { [name] = JsonSerializer.SerializeToElement(sent) };
        ToolArguments.Unwrap(Json(Schema), arguments);
        return arguments[name].GetRawText();
    }

    [Theory]
    [InlineData("list", "[{\"name\":\"a\"}]")]
    [InlineData("list", "null")]
    [InlineData("id", "7")]
    [InlineData("on", "true")]
    [InlineData("share", "0.5")]
    [InlineData("share", "2")]
    public void TextThatSaysWhatTheToolTakesIsRead(string name, string sent) => Assert.Equal(sent, After(name, sent));

    [Theory]
    [InlineData("text", "[1]")]
    [InlineData("either", "[1]")]
    [InlineData("any", "[1]")]
    [InlineData("unknown", "[1]")]
    [InlineData("list", "plain words")]
    [InlineData("list", "[1,")]
    [InlineData("list", "{\"a\":1}")]
    [InlineData("list", "")]
    [InlineData("id", "1.5")]
    [InlineData("on", "1")]
    public void AnyOtherTextStaysText(string name, string sent) => Assert.Equal(JsonSerializer.Serialize(sent, JsonSerializerOptions.Default), After(name, sent));

    [Fact]
    public void WithoutArgumentsOrASchemaNothingHappens()
    {
        ToolArguments.Unwrap(Json(Schema), null);
        var arguments = new Dictionary<string, JsonElement> { ["list"] = JsonSerializer.SerializeToElement("[1]"), ["id"] = Json("3") };
        ToolArguments.Unwrap(Json("{}"), arguments);
        ToolArguments.Unwrap(Json("true"), arguments);
        ToolArguments.Unwrap(Json("{\"properties\":1}"), arguments);

        Assert.Equal(JsonValueKind.String, arguments["list"].ValueKind);
        ToolArguments.Unwrap(Json(Schema), arguments);
        Assert.Equal((JsonValueKind.Array, 3), (arguments["list"].ValueKind, arguments["id"].GetInt32()));
    }
}
