using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class CaptionHallucinationFilterTests
{
    [Theory]
    [InlineData("Thank you for watching!")]
    [InlineData("  thanks for watching... ")]
    [InlineData("PLEASE SUBSCRIBE")]
    [InlineData("Subtitles by Amara.org")]
    [InlineData("amara.org")]
    [InlineData("Sottotitoli creati dalla comunità")]
    [InlineData("Sottotitoli creati dalla comunita Amara.org")]
    [InlineData("Grazie per aver guardato!")]
    [InlineData("Iscriviti al canale.")]
    [InlineData("Thanks for watching, please subscribe!")]
    public void Evaluate_KnownHallucinationPhrasesEnAndIt_AreBlocked(string rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.False(result.IsAccepted);
        Assert.Equal(string.Empty, result.CleanedText);
        Assert.Equal("known_hallucination", result.RejectionReason);
    }

    [Theory]
    [InlineData("[MUSIC]")]
    [InlineData("[APPLAUSE]")]
    [InlineData("[SILENCE]")]
    [InlineData("(musica)")]
    [InlineData("(applausi)")]
    [InlineData("(upbeat music)")]
    [InlineData("♪ instrumental melody ♪")]
    [InlineData("♪ ♫")]
    [InlineData("  [MUSIC]   (applausi)  ")]
    public void Evaluate_PureNonSpeechMarkers_AreBlocked(string rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.False(result.IsAccepted);
        Assert.Equal(string.Empty, result.CleanedText);
        Assert.Equal("non_speech_marker", result.RejectionReason);
    }

    [Fact]
    public void Evaluate_MixedSpeechAndNonSpeechMarkers_StripsMarkersAndNormalizesWhitespace()
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate("  [MUSIC]  Benvenuti   a   tutti (applausi)   questa   mattina! ♪ la la ♪ ");

        Assert.True(result.IsAccepted);
        Assert.Null(result.RejectionReason);
        Assert.Equal("Benvenuti a tutti questa mattina!", result.CleanedText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("    ")]
    public void Evaluate_EmptyOrWhitespace_IsBlocked(string? rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.False(result.IsAccepted);
        Assert.Equal("empty", result.RejectionReason);
    }

    [Theory]
    [InlineData("...")]
    [InlineData("--- !?!")]
    [InlineData(", . ; : -")]
    [InlineData("[MUSIC] ... !!!")]
    public void Evaluate_PunctuationOrSymbolsOnly_IsBlocked(string rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.False(result.IsAccepted);
        Assert.Equal("punctuation_only", result.RejectionReason);
    }

    [Theory]
    [InlineData("sì sì sì sì")]
    [InlineData("hello, hello, hello, hello!")]
    [InlineData("grazie mille grazie mille grazie mille")]
    [InlineData("va bene così va bene così va bene così")]
    [InlineData("introduzione ora ora ora ora")]
    public void Evaluate_DegenerateRepetitionLoops_AreBlocked(string rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.False(result.IsAccepted);
        Assert.Equal("repetition_loop", result.RejectionReason);
    }

    [Fact]
    public void Evaluate_CustomHallucinationPhrases_AreBlockedCaseInsensitivelyAndWordBounded()
    {
        var filter = new CaptionHallucinationFilter(["Sponsor Message", "prova microfono"]);

        CaptionFilterResult blocked1 = filter.Evaluate("SPONSOR MESSAGE!");
        Assert.False(blocked1.IsAccepted);
        Assert.Equal("custom_hallucination", blocked1.RejectionReason);

        CaptionFilterResult blocked2 = filter.Evaluate("Questo è un test: Prova Microfono.");
        Assert.False(blocked2.IsAccepted);
        Assert.Equal("custom_hallucination", blocked2.RejectionReason);

        // Runtime update of custom phrases
        filter.UpdateCustomPhrases(["sigla iniziale"]);
        Assert.True(filter.Evaluate("Sponsor message").IsAccepted);

        CaptionFilterResult blocked3 = filter.Evaluate("Sigla iniziale...");
        Assert.False(blocked3.IsAccepted);
        Assert.Equal("custom_hallucination", blocked3.RejectionReason);
    }

    [Theory]
    [InlineData("Good morning everyone, welcome to the morning session.")]
    [InlineData("Buongiorno a tutti e benvenuti al programma di oggi.")]
    [InlineData("Thank you.")]
    [InlineData("Grazie mille!")]
    [InlineData("Sì, sì, sì, siamo pronti per iniziare.")]
    [InlineData("Capitolo 12, versetto 4.")]
    public void Evaluate_LegitimateSpeech_IsPreserved(string rawText)
    {
        var filter = new CaptionHallucinationFilter();

        CaptionFilterResult result = filter.Evaluate(rawText);

        Assert.True(result.IsAccepted);
        Assert.Null(result.RejectionReason);
        Assert.Equal(rawText, result.CleanedText);
    }
}
