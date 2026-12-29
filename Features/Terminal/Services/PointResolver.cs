using ZoaReference.Features.Charts.Models;
using ZoaReference.Features.Charts.Services;
using ZoaReference.Features.Nasr.Services;

namespace ZoaReference.Features.Terminal.Services;

public record ResolvedPoint(string Ident, string Type, double Latitude, double Longitude);

/// <summary>Turns what a user types for a place (navaid, airport or fix) into coordinates.</summary>
public class PointResolver(NasrDataService nasrDataService, CifpService cifpService)
{
    /// <summary>
    /// Looks for a navaid identifier, then an airport or fix, then a navaid name. Only exact
    /// matches count: a partial name match would turn RNO into the TURNO beacon in Oregon.
    /// </summary>
    public async Task<ResolvedPoint?> Resolve(string ident)
    {
        ident = ident.ToUpperInvariant().Trim();
        var navaid = await nasrDataService.GetNavaidById(ident);
        if (navaid is not null)
        {
            return new ResolvedPoint(ident, "Navaid", navaid.Latitude, navaid.Longitude);
        }

        if (await cifpService.GetPoint(ident) is { } point)
        {
            return new ResolvedPoint(ident, point.Type.ToString(), point.Latitude, point.Longitude);
        }

        var named = (await nasrDataService.SearchNavaids(ident))
            .FirstOrDefault(n => n.Name.Equals(ident, StringComparison.OrdinalIgnoreCase));
        return named is null ? null : new ResolvedPoint(named.Id, "Navaid", named.Latitude, named.Longitude);
    }

    /// <summary>As <see cref="Resolve"/>, but an airport wins over a navaid with the same identifier.</summary>
    public async Task<ResolvedPoint?> ResolveAirportFirst(string ident)
    {
        ident = ident.ToUpperInvariant().Trim();
        return await cifpService.GetPoint(ident) is { Type: CifpPointType.Airport } airport
            ? new ResolvedPoint(ident, airport.Type.ToString(), airport.Latitude, airport.Longitude)
            : await Resolve(ident);
    }
}
