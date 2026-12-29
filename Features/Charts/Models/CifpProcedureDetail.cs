namespace ZoaReference.Features.Charts.Models;

public enum CifpProcedureType
{
    SID,
    STAR,
    Approach
}

/// <summary>
/// One procedure's legs, grouped the way CIFP codes them: the common route, the enroute
/// transitions and the runway transitions (keyed by e.g. <c>RW28B</c>). An approach's
/// common route ends at its missed approach point.
/// </summary>
public record CifpProcedureDetail(
    string Airport,
    string Name,
    CifpProcedureType ProcedureType,
    List<CifpLeg> CommonLegs,
    SortedDictionary<string, List<CifpLeg>> Transitions,
    SortedDictionary<string, List<CifpLeg>> RunwayTransitions);

/// <param name="Altitude">Display form, e.g. <c>FL280-FL240</c>, <c>8000A</c>, or empty.</param>
/// <param name="Speed">Display form, e.g. <c>250K</c>, <c>230K-</c>, or empty.</param>
public record CifpLeg(
    string FixId,
    string Transition,
    int Sequence,
    string Altitude,
    string Speed,
    FixRole Role,
    bool IsMissedApproachPoint);

/// <summary>
/// One (airport, procedure, type) tuple returned by a cross-airport CIFP fix
/// search — e.g. when answering "which procedures contain MYJAW?".
/// </summary>
public record CifpFixUsage(
    string Airport,
    string ProcedureId,
    CifpProcedureType Type);

public enum CifpPointType
{
    Airport,
    Fix
}

public record CifpPoint(CifpPointType Type, double Latitude, double Longitude);
