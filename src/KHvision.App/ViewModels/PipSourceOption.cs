namespace KHvision.App.ViewModels;

/// <summary>
/// Voce del selettore sorgente Picture-in-Picture (PiP / LIS) nella tab dedicata del Deck.
/// </summary>
public sealed record PipSourceOption(string? SourceId, string DisplayLabel)
{
    public static PipSourceOption None { get; } = new(null, "— Nessuna sorgente —");

    public override string ToString() => DisplayLabel;
}
