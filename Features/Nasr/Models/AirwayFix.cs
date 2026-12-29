namespace ZoaReference.Features.Nasr.Models;

/// <summary>
/// One point of an airway. NASR also lists where an airway crosses the U.S. border, with no
/// coordinates: such a point ends an MEA segment but is not a fix.
/// </summary>
public record AirwayFix(
    string FixId,
    string AirwayId,
    int Sequence,
    double Latitude,
    double Longitude)
{
    public const string UsBorder = "U.S. border";

    public bool IsBorder => FixId == UsBorder;
}
