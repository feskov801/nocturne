using FluentAssertions;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
public class DetailCutTests
{
    private const string Emoji = "\U0001F600";
    private static readonly int Length = TreatmentsDataset.MaxDetailLength;

    private static string EmojiAtTheCut() => new string('a', Length - 1) + Emoji + "tail";

    [Fact]
    public void A_treatment_note_over_the_length_is_cut_with_the_pair_whole_and_ends_in_dots()
    {
        TreatmentsDataset.Cut(EmojiAtTheCut()).Should().Be(new string('a', Length - 1) + "...");
        TreatmentsDataset.Cut(new string('a', Length - 2) + Emoji + "tail").Should().Be(new string('a', Length - 2) + Emoji + "...");
    }

    [Fact]
    public void A_treatment_note_up_to_the_length_is_returned_trimmed_and_nothing_else_is_added()
    {
        var atTheLength = new string('a', Length);

        TreatmentsDataset.Cut("  " + atTheLength + "  ").Should().Be(atTheLength);
        TreatmentsDataset.Cut("   ").Should().BeNull();
        TreatmentsDataset.Cut(null).Should().BeNull();
    }

    [Fact]
    public void A_trailing_space_does_not_count_towards_the_length()
    {
        TreatmentsDataset.Cut(new string('a', Length) + " ").Should().Be(new string('a', Length));
    }

    [Fact]
    public void A_device_alarm_description_over_the_length_is_cut_the_same_way()
    {
        SystemEventsDataset.LabelOf(new SystemEvent { EventType = SystemEventType.Alarm, Description = EmojiAtTheCut() })
            .Should().Be("Alarm: " + new string('a', Length - 1) + "...");
    }

    [Fact]
    public void A_device_alarm_description_up_to_the_length_is_named_whole()
    {
        var text = new string('a', Length - 2) + Emoji;

        SystemEventsDataset.LabelOf(new SystemEvent { EventType = SystemEventType.Hazard, Description = text })
            .Should().Be("Hazard: " + text);
    }
}
