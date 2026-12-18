using System.Globalization;
using KHvision.Core.Models;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;

namespace KHvision.Engine.Video;

/// <summary>
/// Enumera telecamere USB e capture card HDMI/SDI tramite Media Foundation (MediaFrameSourceGroup).
/// Raccoglie e deduplica i formati reali supportati (WxH @ fps) selezionando automaticamente il profilo ottimale.
/// </summary>
internal static class CameraDeviceEnumerator
{
    public static async Task<IReadOnlyList<CameraDeviceInfo>> EnumerateCamerasAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<MediaFrameSourceGroup> groups = await MediaFrameSourceGroup.FindAllAsync().AsTask(ct);
        var results = new List<CameraDeviceInfo>(groups.Count);

        foreach (MediaFrameSourceGroup group in groups)
        {
            ct.ThrowIfCancellationRequested();

            MediaFrameSourceInfo? colorInfo = SelectPreferredColorSourceInfo(group);
            if (colorInfo is null)
            {
                continue;
            }

            IReadOnlyList<CameraFormatOption> formats = await QuerySupportedFormatsAsync(group, colorInfo, ct);
            CameraFormatOption? recommended = PickRecommendedFormat(formats);

            string displayName = string.IsNullOrWhiteSpace(group.DisplayName)
                ? (colorInfo.DeviceInformation?.Name ?? "Telecamera Video")
                : group.DisplayName.Trim();

            results.Add(new CameraDeviceInfo(
                DeviceId: group.Id,
                DisplayName: displayName,
                SupportedFormats: formats,
                RecommendedFormat: recommended));
        }

        results.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase));
        return results;
    }

    public static MediaFrameSourceInfo? SelectPreferredColorSourceInfo(MediaFrameSourceGroup group)
    {
        MediaFrameSourceInfo? fallback = null;
        foreach (MediaFrameSourceInfo info in group.SourceInfos)
        {
            if (info.SourceKind != MediaFrameSourceKind.Color)
            {
                continue;
            }

            if (info.MediaStreamType == MediaStreamType.VideoRecord)
            {
                return info;
            }

            if (info.MediaStreamType == MediaStreamType.VideoPreview)
            {
                fallback = info;
            }
            else
            {
                fallback ??= info;
            }
        }

        return fallback;
    }

    public static CameraFormatOption? PickRecommendedFormat(IReadOnlyList<CameraFormatOption> formats)
    {
        if (formats.Count == 0)
        {
            return null;
        }

        // Priorità broadcast: 1080p60 -> 1080p30 -> 720p60 -> 720p30 -> massimo disponibile
        return formats.FirstOrDefault(f => f.Width == 1920 && f.Height == 1080 && f.Fps >= 55.0)
            ?? formats.FirstOrDefault(f => f.Width == 1920 && f.Height == 1080 && f.Fps >= 25.0)
            ?? formats.FirstOrDefault(f => f.Width == 1280 && f.Height == 720 && f.Fps >= 55.0)
            ?? formats.FirstOrDefault(f => f.Width == 1280 && f.Height == 720 && f.Fps >= 25.0)
            ?? formats[0];
    }

    public static string BuildFormatId(int width, int height, double fps, string subtype) =>
        string.Create(CultureInfo.InvariantCulture, $"{width}x{height}@{Math.Round(fps):0}:{subtype}");

    public static int GetSubtypePriority(string subtype)
    {
        if (string.IsNullOrWhiteSpace(subtype))
        {
            return 0;
        }

        return subtype.ToUpperInvariant() switch
        {
            "NV12" => 50,
            "YUY2" => 45,
            "BGRA8" or "ARGB32" or "RGB32" => 40,
            "MJPG" or "MJPEG" => 35,
            "UYVY" => 30,
            _ => 10
        };
    }

    private static async Task<IReadOnlyList<CameraFormatOption>> QuerySupportedFormatsAsync(
        MediaFrameSourceGroup group,
        MediaFrameSourceInfo colorInfo,
        CancellationToken ct)
    {
        var dedup = new Dictionary<(int W, int H, int Fps), CameraFormatOption>();

        // 1. Prova prima i profili video esposti dal driver (veloce, senza aprire il dispositivo)
        if (colorInfo.VideoProfileMediaDescription is { Count: > 0 } profileDescs)
        {
            foreach (MediaCaptureVideoProfileMediaDescription desc in profileDescs)
            {
                TryAddFormat(dedup, (int)desc.Width, (int)desc.Height, desc.FrameRate, desc.Subtype);
            }
        }

        // 2. Se i profili sono vuoti (tipico di webcam USB UVC e capture card HDMI), interroga i formati reali
        // aprendo brevemente MediaCapture in SharedReadOnly (non disturba altre app).
        if (dedup.Count == 0)
        {
            MediaCapture? probe = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                probe = new MediaCapture();
                await probe.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    SourceGroup = group,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu
                }).AsTask(ct);

                if (probe.FrameSources.TryGetValue(colorInfo.Id, out MediaFrameSource? source) && source is not null)
                {
                    foreach (MediaFrameFormat fmt in source.SupportedFormats)
                    {
                        if (fmt.VideoFormat is null || fmt.FrameRate is null || fmt.FrameRate.Denominator == 0)
                        {
                            continue;
                        }

                        double fps = (double)fmt.FrameRate.Numerator / fmt.FrameRate.Denominator;
                        TryAddFormat(
                            dedup,
                            (int)fmt.VideoFormat.Width,
                            (int)fmt.VideoFormat.Height,
                            fps,
                            fmt.Subtype ?? string.Empty);
                    }
                }
            }
            catch
            {
                // Se il dispositivo rifiuta il probe (es. privacy o occupato in esclusiva), restituisce elenco vuoto -> Auto
            }
            finally
            {
                probe?.Dispose();
            }
        }

        var list = dedup.Values.ToList();
        list.Sort((a, b) =>
        {
            int pixelCmp = (b.Width * b.Height).CompareTo(a.Width * a.Height);
            if (pixelCmp != 0)
            {
                return pixelCmp;
            }

            return b.Fps.CompareTo(a.Fps);
        });

        return list;
    }

    private static void TryAddFormat(
        Dictionary<(int W, int H, int Fps), CameraFormatOption> dedup,
        int width,
        int height,
        double fps,
        string subtype)
    {
        if (width < 160 || height < 120 || fps < 5.0 || fps > 240.0 || double.IsNaN(fps) || double.IsInfinity(fps))
        {
            return;
        }

        int roundedFps = (int)Math.Round(fps);
        var key = (width, height, roundedFps);
        string cleanSubtype = string.IsNullOrWhiteSpace(subtype) ? "AUTO" : subtype.ToUpperInvariant();
        var candidate = new CameraFormatOption(
            FormatId: BuildFormatId(width, height, fps, cleanSubtype),
            Width: width,
            Height: height,
            Fps: fps,
            Subtype: cleanSubtype);

        if (!dedup.TryGetValue(key, out CameraFormatOption? existing) ||
            GetSubtypePriority(candidate.Subtype) > GetSubtypePriority(existing.Subtype))
        {
            dedup[key] = candidate;
        }
    }
}
