namespace ZoaReference.Common;

/// <summary>Great-circle distance and bearing between coordinates in decimal degrees.</summary>
public static class GeoMath
{
    private const double EarthRadiusNm = 3440.065;

    private static readonly string[] CompassPoints =
    [
        "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE",
        "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"
    ];

    public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
    {
        var dLat = double.DegreesToRadians(lat2 - lat1);
        var dLon = double.DegreesToRadians(lon2 - lon1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(double.DegreesToRadians(lat1)) * Math.Cos(double.DegreesToRadians(lat2)) *
                Math.Pow(Math.Sin(dLon / 2), 2);
        return EarthRadiusNm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    /// <summary>Initial true bearing from the first point to the second, in [0, 360).</summary>
    public static double InitialBearing(double lat1, double lon1, double lat2, double lon2)
    {
        var phi1 = double.DegreesToRadians(lat1);
        var phi2 = double.DegreesToRadians(lat2);
        var dLon = double.DegreesToRadians(lon2 - lon1);
        var x = Math.Sin(dLon) * Math.Cos(phi2);
        var y = Math.Cos(phi1) * Math.Sin(phi2) - Math.Sin(phi1) * Math.Cos(phi2) * Math.Cos(dLon);
        return (double.RadiansToDegrees(Math.Atan2(x, y)) + 360) % 360;
    }

    /// <summary>Smallest angle between two bearings, in [0, 180].</summary>
    public static double AngleBetween(double bearing1, double bearing2)
    {
        var difference = Math.Abs(bearing1 - bearing2) % 360;
        return difference > 180 ? 360 - difference : difference;
    }

    public static string CompassPoint(double bearing) =>
        CompassPoints[(int)Math.Round(bearing / 22.5) % CompassPoints.Length];
}
