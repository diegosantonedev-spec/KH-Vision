namespace KHvision.Core.Enums;

/// <summary>
/// Comportamento di una sorgente video al raggiungimento della fine file (EOF).
/// </summary>
public enum MediaEndAction
{
    /// <summary>
    /// Trattiene pulito l'ultimo fotogramma video e invia silenzio audio (default sicuro da evento).
    /// </summary>
    HoldLastFrame = 0,

    /// <summary>
    /// Esegue una transizione sicura verso SAFE SLATE se la sorgente è in Program.
    /// </summary>
    FadeToSafeSlate = 1,

    /// <summary>
    /// Riavvia in modo continuo da 00:00.
    /// </summary>
    Loop = 2
}
