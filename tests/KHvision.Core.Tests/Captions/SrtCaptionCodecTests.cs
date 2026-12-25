using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class SrtCaptionCodecTests
{
    [Fact]
    public void Parse_SupportsCommaAndDotMilliseconds_Bom_CrLf_HtmlTags_AndMultiline()
    {
        string srt =
            "\uFEFF" +
            "1\r\n" +
            "00:00:01,500 --> 00:00:04,250\r\n" +
            "<i>Benvenuti</i> alla <b>sessione</b>!\r\n" +
            "<font color=\"#FFFF00\">Seconda riga</font>   pulita\r\n" +
            "\r\n" +
            "2\n" +
            "00:01:02.50 --> 00:01:05.7 X1:000 Y1:000\n" +
            "Riga uno<br/>Riga due &amp; tre\n" +
            "\n" +
            "00:02:00,000 --> 00:02:03,000\n" +
            "Senza numero progressivo\n";

        IReadOnlyList<TimedCaptionEntry> entries = SrtCaptionCodec.Parse(srt);

        Assert.Equal(3, entries.Count);

        Assert.Equal(TimeSpan.FromMilliseconds(1500), entries[0].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(4250), entries[0].End);
        Assert.Equal("Benvenuti alla sessione!\nSeconda riga pulita", entries[0].Text);

        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(2500), entries[1].Start);
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(5700), entries[1].End);
        Assert.Equal("Riga uno\nRiga due & tre", entries[1].Text);

        Assert.Equal(TimeSpan.FromMinutes(2), entries[2].Start);
        Assert.Equal(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3), entries[2].End);
        Assert.Equal("Senza numero progressivo", entries[2].Text);
    }

    [Fact]
    public void Parse_MalformedBlocks_AreIgnoredWithoutThrowing()
    {
        string malformedSrt =
            "not-a-block\n" +
            "still garbage\n" +
            "\n" +
            "1\n" +
            "00:00:10,000 --> 00:00:05,000\n" +
            "Reversed range must be ignored\n" +
            "\n" +
            "2\n" +
            "00:00:10,000 --> 00:00:10,000\n" +
            "Zero duration must be ignored\n" +
            "\n" +
            "3\n" +
            "99:99:99,000 --> 00:00:20,000\n" +
            "Invalid minutes/seconds\n" +
            "\n" +
            "4\n" +
            "00:00:12,000 --> 00:00:15,500\n" +
            "   <i>   </i>  \n" +
            "\n" +
            "5\n" +
            "00:00:20,000 --> 00:00:23,250\n" +
            "Unico blocco valido\n";

        IReadOnlyList<TimedCaptionEntry> entries = SrtCaptionCodec.Parse(malformedSrt);

        TimedCaptionEntry only = Assert.Single(entries);
        Assert.Equal(TimeSpan.FromSeconds(20), only.Start);
        Assert.Equal(TimeSpan.FromMilliseconds(23250), only.End);
        Assert.Equal("Unico blocco valido", only.Text);
    }

    [Fact]
    public void Parse_NullOrEmpty_ReturnsEmptyList()
    {
        Assert.Empty(SrtCaptionCodec.Parse(null));
        Assert.Empty(SrtCaptionCodec.Parse(string.Empty));
        Assert.Empty(SrtCaptionCodec.Parse("   \r\n  "));
    }

    [Fact]
    public void Serialize_ThenParse_RoundTripsExactEntriesAndMultilineText()
    {
        TimedCaptionEntry[] source =
        [
            new(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(2750), "Prima frase di apertura."),
            new(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(5123), TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(9876), "Riga uno\nRiga due"),
            new(TimeSpan.FromHours(25) + TimeSpan.FromSeconds(4), TimeSpan.FromHours(25) + TimeSpan.FromSeconds(7), "Oltre 24 ore"),
            // Invalid entries must be skipped safely by Serialize
            new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), "Zero duration"),
            new(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(15), "   ")
        ];

        string serialized = SrtCaptionCodec.Serialize(source);
        Assert.Contains("00:00:00,250 --> 00:00:02,750", serialized, StringComparison.Ordinal);
        Assert.Contains("00:01:05,123 --> 00:01:09,876", serialized, StringComparison.Ordinal);
        Assert.Contains("25:00:04,000 --> 25:00:07,000", serialized, StringComparison.Ordinal);

        IReadOnlyList<TimedCaptionEntry> parsed = SrtCaptionCodec.Parse(serialized);

        Assert.Equal(3, parsed.Count);
        Assert.Equal(source[0], parsed[0]);
        Assert.Equal(source[1], parsed[1]);
        Assert.Equal(source[2], parsed[2]);
    }
}
