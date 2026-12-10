using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace OpenVulScan.Tests;

public class RulesListCommandTests
{
    [Fact]
    public async Task RulesListJsonHasNoUnicodeEscapes()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("json", enabledOnly: false, stream);

        Assert.Equal(0, result);
        var output = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain("\\u", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RulesListTextFormatReturnsTableWithHeaders()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("text", enabledOnly: false, stream);

        Assert.Equal(0, result);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        var output = await reader.ReadToEndAsync();
        Assert.Contains("Code", output, StringComparison.Ordinal);
        Assert.Contains("Level", output, StringComparison.Ordinal);
        Assert.Contains("Category", output, StringComparison.Ordinal);
        Assert.Contains("Cwe", output, StringComparison.Ordinal);
        Assert.Contains("Capabilities", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RulesListJsonFormatReturnsParseableJson()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("json", enabledOnly: false, stream);

        Assert.Equal(0, result);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        var output = await reader.ReadToEndAsync();
        Assert.False(string.IsNullOrWhiteSpace(output));
        var doc = JsonDocument.Parse(output);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
    }

    [Fact]
    public async Task RulesListEnabledOnlyFlagReturnsSuccess()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("text", enabledOnly: true, stream);

        Assert.Equal(0, result);
    }

    [Fact]
    public async Task RulesListJsonContainsExpectedFields()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("json", enabledOnly: false, stream);

        Assert.Equal(0, result);
        stream.Position = 0;
        var doc = await JsonSerializer.DeserializeAsync<JsonElement>(stream);
        Assert.Equal(JsonValueKind.Array, doc.ValueKind);

        foreach (var element in doc.EnumerateArray())
        {
            Assert.True(element.TryGetProperty("code", out _));
            Assert.True(element.TryGetProperty("level", out _));
            Assert.True(element.TryGetProperty("category", out _));
            Assert.True(element.TryGetProperty("cwe", out _));
            Assert.True(element.TryGetProperty("capabilities", out _));
        }
    }

    [Fact]
    public async Task RulesListJsonContainsTitleAndTags()
    {
        using var stream = new MemoryStream();

        var result = await RulesListCommandHandler.ExecuteAsync("json", enabledOnly: false, stream);

        Assert.Equal(0, result);
        stream.Position = 0;
        var doc = await JsonSerializer.DeserializeAsync<JsonElement>(stream);
        var codes = new System.Collections.Generic.List<string>();
        foreach (var element in doc.EnumerateArray())
        {
            Assert.True(element.TryGetProperty("code", out var code));
            Assert.True(element.TryGetProperty("title", out var title));
            Assert.False(string.IsNullOrEmpty(title.GetString()));
            Assert.True(element.TryGetProperty("tags", out var tags));
            Assert.Equal(JsonValueKind.Array, tags.ValueKind);
            Assert.True(element.TryGetProperty("level", out _));
            Assert.True(element.TryGetProperty("cwe", out _));
            Assert.True(element.TryGetProperty("category", out _));
            codes.Add(code.GetString()!);
        }

        Assert.NotEmpty(codes);
        var sorted = new System.Collections.Generic.List<string>(codes);
        sorted.Sort(StringComparer.Ordinal);
        Assert.Equal(sorted, codes);
    }
}
