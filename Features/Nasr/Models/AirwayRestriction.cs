namespace ZoaReference.Features.Nasr.Models;

/// <summary>
/// MEA/MOCA altitude restriction from a NASR AWY1 record. Altitudes are in
/// feet. <paramref name="Sequence"/> links to <see cref="AirwayFix.Sequence"/>:
/// the restriction covers the segment from the fix with this sequence to the next one.
/// </summary>
/// <param name="GnssMea">MEA for GNSS navigation, the only one T and Q routes have.</param>
/// <param name="IsGap">Whether the airway stops at this fix and resumes at the next one.</param>
public record AirwayRestriction(
    string AirwayId,
    int Sequence,
    DirectionalMea? Mea,
    DirectionalMea? GnssMea,
    int? Moca,
    bool IsGap)
{
    /// <summary>The conventional MEA where the segment has one, else the GNSS MEA.</summary>
    public DirectionalMea? EffectiveMea => Mea ?? GnssMea;

    public bool IsGnssOnly => Mea is null && GnssMea is not null;
}
