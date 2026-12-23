using KHvision.Core.Cues;
using Xunit;

namespace KHvision.Core.Tests;

public sealed class CueNumberingHelperTests
{
    [Theory]
    [InlineData(null, "1")]
    [InlineData("", "1")]
    [InlineData("1", "2")]
    [InlineData("2", "3")]
    [InlineData("1.5", "2")]
    [InlineData("1A", "2")]
    [InlineData("INTRO", "INTRO.1")]
    public void GenerateNext_FromSingleNumber_ProducesExpectedValue(string? lastNumber, string expected)
    {
        string result = CueNumberingHelper.GenerateNext(lastNumber);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void GenerateNext_FromCueList_SkipsHeadersAndReturnsNextInteger()
    {
        List<CueItem> cues =
        [
            new() { Type = CueItemType.SectionHeader, Number = "", Title = "Intro" },
            new() { Number = "1", Title = "Uno" },
            new() { Number = "1.5", Title = "Inserito" },
            new() { Number = "2", Title = "Due" }
        ];

        Assert.Equal("3", CueNumberingHelper.GenerateNext(cues));
    }

    [Theory]
    [InlineData("1", "2", "1.5")]
    [InlineData("1", "1.5", "1.25")]
    [InlineData("1", "1.25", "1.125")]
    [InlineData("2", "4", "3")]
    [InlineData(null, "1", "0.5")]
    [InlineData(null, "2", "1")]
    [InlineData("2", null, "3")]
    [InlineData(null, null, "1")]
    public void GenerateBetween_NumericValues_ReturnsExactMidpointWithoutTrailingZeros(
        string? previous,
        string? next,
        string expected)
    {
        string result = CueNumberingHelper.GenerateBetween(previous, next);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("1A", "2")]
    [InlineData("1", "1A")]
    [InlineData("1A", "1B")]
    [InlineData("INTRO", "OUTRO")]
    [InlineData("5", "2")]
    public void GenerateBetween_AlphanumericOrOutOfOrder_NeverThrowsAndReturnsDistinctValue(
        string previous,
        string next)
    {
        string result = CueNumberingHelper.GenerateBetween(previous, next);

        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.NotEqual(previous, result, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(next, result, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenerateForInsert_InsertsBetweenExistingCuesAndAvoidsDuplicates()
    {
        List<CueItem> cues =
        [
            new() { Number = "1", Title = "A" },
            new() { Number = "1.5", Title = "B" },
            new() { Number = "2", Title = "C" }
        ];

        Assert.Equal("1.25", CueNumberingHelper.GenerateForInsert(cues, insertIndex: 1));
        Assert.Equal("1.75", CueNumberingHelper.GenerateForInsert(cues, insertIndex: 2));
        Assert.Equal("3", CueNumberingHelper.GenerateForInsert(cues, insertIndex: 3));
        Assert.Equal("0.5", CueNumberingHelper.GenerateForInsert(cues, insertIndex: 0));
    }
}
