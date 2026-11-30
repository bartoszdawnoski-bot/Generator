namespace Winder.Core.Models;

public enum WindingMode
{
    Orthocyclic, // 0
    Helical // 1
}

public enum WindingAlignment { Left, Center, Right }
public enum WindingTargetType
{
    /// <summary>
    /// Zapełnij całe okno karkasu
    /// </summary>
    FillBobbin, // 0
    /// <summary>
    /// Dokładna liczba zwojów
    /// </summary>
    ByTurns, // 1
    /// <summary>
    /// Ddokładna liczba warstw
    /// </summary>
    ByLayers // 2

}

/// <summary>
/// Pełny opis pojedynczego zlecenia nawijania 
/// (jaki drut, jaki cel, prędkości, taper naciągu, luzy).
/// </summary>
public sealed record WindingJob
{
    /// <summary>
    /// Specyfikacja drutu
    /// </summary>
    public required WireSpec Wire { get; init; }
    /// <summary>
    /// Określają, jak prowadnica (X) układa drut względem obracającego się wrzeciona (Y)
    /// Helical (śrubowy): Prowadnica X jedzie płynnie i bez przerwy od początku do końca karkasu, podczas gdy wrzeciono Y się kręci
    /// Orthocyclic (ortocykliczny): Nawijanie precyzyjne z maksymalnym upakowaniem miedzi. Przez większość obrotu (np. 90%) prowadnica X stoi w miejscu,
    /// </summary>
    public WindingMode Mode { get; set; } = WindingMode.Orthocyclic;
    /// <summary>
    /// Tryb nawijania
    /// ByTurns (TargetTurns): Nawijasz konkretną liczbę zwojów 
    /// ByLayers (TargetLayers): Nawijasz konkretną liczbę pełnych warstw
    /// </summary>
    public WindingTargetType TargetType { get; set; } = WindingTargetType.FillBobbin;

    public WindingAlignment Alignment { get; set; } = WindingAlignment.Left;
    public double? ActiveZoneWidthMm { get; set; } = null;
    public int? TargetTurns { get; set; } = null;
    public int? TargetLayers { get; set; } = null;
    /// <summary>
    /// Procent wysokości okna zapełniony w trybie FillBobin
    /// </summary>
    public double BobbinFillFactor { get; set; } = 0.90;
    public double? TensionOverrideGrams { get; set; } = null;
    /// <summary>
    /// Współczynnik stopniowego zmniejszania naciągu na kolejnych warstwach.
    /// Przy wielu warstwach siła ściskająca się sumuje
    /// </summary>
    public double TensionTaperFactor { get; set; } = 0.90;
    public double StartOffsetMm { get; set; } = 0.0;
    /// <summary>
    /// Docelowa prędkość liniowa podawania drutu (w mm/s). Ponieważ każda kolejna warstwa ma coraz większy obwód (LayerPerimeter), utrzymanie stałej prędkości 
    /// drutu wymaga stopniowego zwalniania obrotów wrzeciona na wyższych warstwach
    /// </summary>
    public double TargetLinearSpeedMmPerSec { get; set; } = 150.0;
    /// <summary>
    /// Twarde ograniczenie obrotów wrzeciona (RPM).
    /// </summary>
    public double MaxSpindleRpm { get; set; } = 500.0;
    public double BacklashXMm { get; set; } = 0.0;
    /// <summary>
    /// CrossoverAngleDeg: Kąt w stopniach (z pełnych 360°), podczas którego w trybie Orthocyclic drut robi ten przeskok na kolejny zwój. 
    /// Przykładowo 36° oznacza, że 10% obrotu to przeskok po skosie
    /// </summary>
    public double CrossoverAngleDeg { get; set; } = 45.0;
    public int SegmentsPerTurnSquare { get; set; } = 24;

}
