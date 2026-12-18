namespace KHvision.Core.Enums;

/// <summary>
/// Tipologia di layer Downstream Keyer (DSK) renderizzato in GPU sopra il Program (PGM) e sotto FTB.
/// </summary>
public enum DskOverlayKind
{
    None = 0,
    LowerThird = 1,
    NoticeBanner = 2,
    EventLogo = 3
}

/// <summary>
/// Posizionamento orizzontale del sottopancia (Lower Third) o della fascia avviso dentro la title-safe area.
/// </summary>
public enum DskLowerThirdPosition
{
    BottomLeft = 0,
    BottomCenter = 1,
    BottomRight = 2
}

/// <summary>
/// Angolo della safe-area (margine 5%) per il Logo Evento (Bug) nel Downstream Keyer.
/// </summary>
public enum DskLogoCorner
{
    TopRight = 0,
    TopLeft = 1,
    BottomRight = 2,
    BottomLeft = 3
}
