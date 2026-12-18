using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.Engine.Video;

/// <summary>
/// Fornisce le due sorgenti integrate di sistema di KHvision (non eliminabili).
/// Ulteriori sorgenti reali (Media/App/Camera) verranno aggiunte in Fase 4.
/// </summary>
public sealed class SystemSourceProvider : ISourceProvider
{
    public const string SafeSlateId = "sys-safe-slate";
    public const string TestBarsId = "sys-test-bars";

    public IReadOnlyList<InputSource> GetInitialSources() =>
    [
        new InputSource
        {
            Id = SafeSlateId,
            SlotNumber = 1,
            Name = "SAFE SLATE",
            ShortTag = "SLATE",
            TechnicalSpec = "1920x1080 · STANDBY",
            Kind = SourceKind.SafeSlate,
            HasAudio = false,
            IsSystemSource = true,
            AudioSeed = 0.0
        },
        new InputSource
        {
            Id = TestBarsId,
            SlotNumber = 2,
            Name = "TEST BARS",
            ShortTag = "SMPTE",
            TechnicalSpec = "1920x1080 · 60FPS SYNC",
            Kind = SourceKind.TestBars,
            HasAudio = true,
            IsSystemSource = true,
            AudioSeed = 1.0
        }
    ];
}
