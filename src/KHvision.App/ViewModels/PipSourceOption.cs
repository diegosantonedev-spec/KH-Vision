using KHvision.Core.Localization;

namespace KHvision.App.ViewModels;

/// <summary>
/// Voce del selettore sorgente Picture-in-Picture (PiP / LIS) nella tab dedicata del Deck.
/// </summary>
public sealed record PipSourceOption(string? SourceId, string DisplayLabel)
{
    public static PipSourceOption None => new(null, LocalizationService.Instance.Get("Main_Pip_NoSource"));

    public override string ToString() => DisplayLabel;
}
