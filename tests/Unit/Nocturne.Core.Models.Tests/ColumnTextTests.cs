using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ColumnTextTests
{
    private const string Emoji = "\U0001F600";

    [Fact]
    public void Fit_never_ends_on_half_a_pair()
    {
        ColumnText.Fit(new string('a', 4) + Emoji + "tail", 5).Should().Be("aaaa");
        ColumnText.Fit(new string('a', 3) + Emoji + "tail", 5).Should().Be("aaa" + Emoji);
    }

    [Theory]
    [InlineData("abcde", 5, "abcde")]
    [InlineData("abc", 5, "abc")]
    [InlineData("abcdef", 5, "abcde...")]
    public void Cut_leaves_text_up_to_the_length_and_marks_a_longer_one(string text, int length, string expected) =>
        ColumnText.Cut(text, length, "...").Should().Be(expected);

    [Fact]
    public void Cut_ends_a_longer_text_in_the_marker_given()
    {
        ColumnText.Cut("abcdef", 3, "…").Should().Be("abc…");
    }

    [Fact]
    public void Cut_keeps_a_surrogate_pair_whole_when_its_first_half_falls_at_the_cut()
    {
        ColumnText.Cut(new string('a', 4) + Emoji + "tail", 5, "...").Should().Be("aaaa...");
        ColumnText.Cut(new string('a', 3) + Emoji + "tail", 5, "...").Should().Be("aaa" + Emoji + "...");
    }

    [Fact]
    public void Cut_returns_a_pair_that_ends_exactly_at_the_length_unchanged()
    {
        var text = new string('a', 3) + Emoji;

        ColumnText.Cut(text, 5, "...").Should().Be(text);
    }
}
