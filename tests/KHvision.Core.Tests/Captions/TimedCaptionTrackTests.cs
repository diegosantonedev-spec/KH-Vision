using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class TimedCaptionTrackTests
{
    [Fact]
    public void GetActiveEntryAt_BinarySearchCoversBeforeInsideBetweenTouchingAndAfterIntervals()
    {
        var track = new TimedCaptionTrack(
            sourceKind: TimedCaptionSourceKind.SidecarSrt,
            language: "it",
            isComplete: true,
            initialEntries:
            [
                new TimedCaptionEntry(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), "Primo"),
                new TimedCaptionEntry(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8), "Secondo adiacente"),
                new TimedCaptionEntry(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(14), "Terzo dopo pausa")
            ]);

        Assert.Equal(TimedCaptionSourceKind.SidecarSrt, track.SourceKind);
        Assert.Equal("it", track.Language);
        Assert.True(track.IsComplete);
        Assert.Equal(TimeSpan.FromSeconds(14), track.CoveredUntil);

        // Prima / negativo
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(-1)));
        Assert.Null(track.GetActiveEntryAt(TimeSpan.Zero));
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromMilliseconds(1999)));

        // Esatto Start e interno del primo
        Assert.Equal("Primo", track.GetActiveEntryAt(TimeSpan.FromSeconds(2))?.Text);
        Assert.Equal("Primo", track.GetActiveEntryAt(TimeSpan.FromMilliseconds(4999))?.Text);

        // Frontiera esatta tra adiacenti [2,5) e [5,8) -> seleziona il secondo senza ambiguità
        Assert.Equal("Secondo adiacente", track.GetActiveEntryAt(TimeSpan.FromSeconds(5))?.Text);
        Assert.Equal("Secondo adiacente", track.GetActiveEntryAt(TimeSpan.FromSeconds(7.5))?.Text);

        // Tra intervalli (esatto End = 8s escluso)
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(8)));
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(9)));

        // Terzo intervallo e dopo la fine
        Assert.Equal("Terzo dopo pausa", track.GetActiveEntryAt(TimeSpan.FromSeconds(10))?.Text);
        Assert.Equal("Terzo dopo pausa", track.GetActiveEntryAt(TimeSpan.FromMilliseconds(13999))?.Text);
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(14)));
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void AppendWindow_ProgressiveLookAhead_UpdatesCoveredUntilAndHandlesBoundaryDuplicatesAndOverlaps()
    {
        var track = new TimedCaptionTrack(
            sourceKind: TimedCaptionSourceKind.PreRenderingInProgress,
            language: "it");

        Assert.False(track.IsComplete);
        Assert.Equal(TimeSpan.Zero, track.CoveredUntil);
        Assert.Null(track.GetActiveEntryAt(TimeSpan.FromSeconds(1)));

        // Finestra 1: 0..10s
        track.AppendWindow(
            [
                new TimedCaptionEntry(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "Benvenuti."),
                new TimedCaptionEntry(TimeSpan.FromSeconds(8.8), TimeSpan.FromSeconds(10.2), "Frase sul bordo")
            ],
            coveredUntil: TimeSpan.FromSeconds(10));

        Assert.Equal(2, track.Count);
        Assert.Equal(TimeSpan.FromSeconds(10.2), track.CoveredUntil);
        Assert.False(track.IsComplete);

        // Finestra 2: 9..20s (con duplicato sul bordo + sovrapposizione su frase nuova)
        track.AppendWindow(
            [
                // Duplicato equivalente sul bordo (punteggiatura diversa, timing leggermente shiftato) -> fuso
                new TimedCaptionEntry(TimeSpan.FromSeconds(9.0), TimeSpan.FromSeconds(10.5), "Frase sul bordo!"),
                // Nuova frase che inizia leggermente prima della fine della precedente -> trim pulito della precedente
                new TimedCaptionEntry(TimeSpan.FromSeconds(10.3), TimeSpan.FromSeconds(13.0), "Continua il discorso."),
                new TimedCaptionEntry(TimeSpan.FromSeconds(15.0), TimeSpan.FromSeconds(18.0), "Conclusione.")
            ],
            coveredUntil: TimeSpan.FromSeconds(20),
            markComplete: true);

        Assert.True(track.IsComplete);
        Assert.Equal(TimeSpan.FromSeconds(20), track.CoveredUntil);
        Assert.Equal(4, track.Count);

        // Verifica assenza sovrapposizioni e coerenza lookup
        IReadOnlyList<TimedCaptionEntry> entries = track.Entries;
        for (int i = 1; i < entries.Count; i++)
        {
            Assert.True(entries[i - 1].End <= entries[i].Start,
                $"Entries {i - 1} and {i} overlap: {entries[i - 1]} vs {entries[i]}");
        }

        Assert.Equal("Frase sul bordo!", track.GetActiveEntryAt(TimeSpan.FromSeconds(9.5))?.Text);
        Assert.Equal("Continua il discorso.", track.GetActiveEntryAt(TimeSpan.FromSeconds(10.4))?.Text);
        Assert.Equal("Conclusione.", track.GetActiveEntryAt(TimeSpan.FromSeconds(16.0))?.Text);

        track.MarkComplete(TimeSpan.FromSeconds(22), TimedCaptionSourceKind.PreRenderedCache);
        Assert.Equal(TimeSpan.FromSeconds(22), track.CoveredUntil);
        Assert.Equal(TimedCaptionSourceKind.PreRenderedCache, track.SourceKind);
    }

    [Fact]
    public async Task ConcurrentReadersAndProgressiveWriter_RemainConsistentWithoutExceptions()
    {
        var track = new TimedCaptionTrack(TimedCaptionSourceKind.PreRenderingInProgress, "en");
        using var cts = new CancellationTokenSource();

        Task writer = Task.Run(() =>
        {
            for (int w = 0; w < 50; w++)
            {
                var start = TimeSpan.FromSeconds(w * 2);
                track.AppendWindow(
                    [new TimedCaptionEntry(start, start + TimeSpan.FromSeconds(1.8), $"Line {w}")],
                    coveredUntil: start + TimeSpan.FromSeconds(2));
            }

            track.MarkComplete(TimeSpan.FromSeconds(100), TimedCaptionSourceKind.PreRenderedCache);
        });

        Task reader = Task.Run(() =>
        {
            while (!writer.IsCompleted)
            {
                for (int s = 0; s < 100; s += 3)
                {
                    TimedCaptionEntry? e = track.GetActiveEntryAt(TimeSpan.FromSeconds(s + 0.5));
                    if (e is not null)
                    {
                        Assert.True(e.Start <= TimeSpan.FromSeconds(s + 0.5));
                        Assert.True(TimeSpan.FromSeconds(s + 0.5) < e.End);
                    }
                }
            }
        }, cts.Token);

        await Task.WhenAll(writer, reader);
        Assert.Equal(50, track.Count);
        Assert.True(track.IsComplete);
        Assert.Equal("Line 49", track.GetActiveEntryAt(TimeSpan.FromSeconds(98.5))?.Text);
    }
}
