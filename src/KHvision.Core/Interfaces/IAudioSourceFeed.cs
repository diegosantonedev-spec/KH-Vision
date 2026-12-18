namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto modulare di un feed audio 32-bit IEEE Float Stereo (48.000 Hz) privo di dipendenze OS/NAudio.
/// Progettato per zero allocazioni sul thread audio (sorgenti di sistema, media FFmpeg, WGC, capture).
/// </summary>
public interface IAudioSourceFeed
{
    string SourceId { get; }

    /// <summary>
    /// Riempie il buffer stereo interleaved con <paramref name="sampleCount"/> campioni float (frame * 2).
    /// </summary>
    void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled);
}
