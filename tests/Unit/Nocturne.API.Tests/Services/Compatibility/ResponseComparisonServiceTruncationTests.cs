using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Models.Compatibility;
using Nocturne.API.Services.Compatibility;
using Xunit;

namespace Nocturne.API.Tests.Services.Compatibility;

[Trait("Category", "Unit")]
public class ResponseComparisonServiceTruncationTests
{
    private const string Emoji = "\U0001F600";

    private static TargetResponse Text(string target, string text) => new()
    {
        Target = target,
        StatusCode = 200,
        IsSuccess = true,
        ContentType = "text/plain",
        Body = Encoding.UTF8.GetBytes(text),
    };

    private static async Task<ResponseDiscrepancy> Discrepancy(string nightscout)
    {
        var service = new ResponseComparisonService(
            Options.Create(new CompatibilityProxyConfiguration()),
            TimeProvider.System,
            NullLogger<ResponseComparisonService>.Instance);

        var result = await service.CompareResponsesAsync(Text("Nightscout", nightscout), Text("Nocturne", "short"), "correlation");

        return result.Discrepancies.Single();
    }

    [Fact]
    public async Task A_differing_text_over_200_characters_is_logged_cut_before_half_a_pair_and_ends_in_dots()
    {
        var cutBefore = await Discrepancy(new string('a', 199) + Emoji + "tail");
        var keptWhole = await Discrepancy(new string('a', 198) + Emoji + "tail");

        cutBefore.NightscoutValue.Should().Be(new string('a', 199) + "...");
        keptWhole.NightscoutValue.Should().Be(new string('a', 198) + Emoji + "...");
        cutBefore.NocturneValue.Should().Be("short");
    }

    [Fact]
    public async Task A_differing_text_up_to_200_characters_is_logged_whole()
    {
        var text = new string('a', 198) + Emoji;

        (await Discrepancy(text)).NightscoutValue.Should().Be(text);
    }
}
