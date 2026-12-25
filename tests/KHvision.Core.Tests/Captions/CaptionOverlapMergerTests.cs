using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class CaptionOverlapMergerTests
{
    [Theory]
    [InlineData("E poi disse ai suoi", "suoi discepoli", "discepoli")]
    [InlineData("E poi disse ai suoi", "ai suoi discepoli", "discepoli")]
    [InlineData("E poi disse ai suoi", "disse ai suoi discepoli di andare", "discepoli di andare")]
    [InlineData("E poi disse ai suoi", "poi disse ai suoi discepoli", "discepoli")]
    public void RemoveOverlappingPrefix_DeduplicatesOneToFourOverlappingWords(
        string previous,
        string incoming,
        string expected)
    {
        string result = CaptionOverlapMerger.RemoveOverlappingPrefix(previous, incoming);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void RemoveOverlappingPrefix_IsCaseInsensitiveAndIgnoresEdgePunctuation()
    {
        string result = CaptionOverlapMerger.RemoveOverlappingPrefix(
            "Benvenuti alla sessione mattutina,",
            "Sessione mattutina. Iniziamo subito!");

        Assert.Equal("Iniziamo subito!", result);
    }

    [Fact]
    public void RemoveOverlappingPrefix_CapsOverlapWindowAtFourWords()
    {
        // 5 parole identiche: il tetto predefinito è 4 parole
        string result = CaptionOverlapMerger.RemoveOverlappingPrefix(
            "uno due tre quattro cinque",
            "uno due tre quattro cinque sei");

        // Nessuna corrispondenza da 4/3/2/1 tra suffisso ("due tre quattro cinque") e prefisso ("uno ...")
        Assert.Equal("uno due tre quattro cinque sei", result);
    }

    [Fact]
    public void RemoveOverlappingPrefix_WhenIncomingFullyCovered_ReturnsEmpty()
    {
        string result = CaptionOverlapMerger.RemoveOverlappingPrefix(
            "E poi disse ai suoi discepoli.",
            "ai suoi discepoli");

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void RemoveOverlappingPrefix_WhenNoOverlap_PreservesIncomingWithoutFalseRemoval()
    {
        string result = CaptionOverlapMerger.RemoveOverlappingPrefix(
            "Buongiorno a tutti i presenti.",
            "Oggi parleremo della nuova regia video.");

        Assert.Equal("Oggi parleremo della nuova regia video.", result);
    }

    [Fact]
    public void RemoveOverlappingPrefix_HandlesNullOrEmptySafely()
    {
        Assert.Equal("Ciao mondo", CaptionOverlapMerger.RemoveOverlappingPrefix(null, "  Ciao mondo  "));
        Assert.Equal("Ciao mondo", CaptionOverlapMerger.RemoveOverlappingPrefix("   ", "Ciao mondo"));
        Assert.Equal(string.Empty, CaptionOverlapMerger.RemoveOverlappingPrefix("Ciao", "   "));
        Assert.Equal(string.Empty, CaptionOverlapMerger.RemoveOverlappingPrefix("Ciao", null));
    }
}
