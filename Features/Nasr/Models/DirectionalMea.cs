using ZoaReference.Common;

namespace ZoaReference.Features.Nasr.Models;

/// <summary>
/// An MEA in feet. Some segments have a second one for the opposite direction, and then
/// each has a compass direction such as <c>NE</c>; otherwise the directions are empty.
/// </summary>
public record DirectionalMea(int Feet, string Direction, int? OppositeFeet, string OppositeDirection)
{
    private static readonly string[] CompassDirections = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

    /// <summary>
    /// The MEA for a segment flown on a bearing. The higher one applies when the bearing is
    /// unknown or fits both directions equally.
    /// </summary>
    public int FeetFor(double? bearing)
    {
        if (OppositeFeet is not { } opposite)
        {
            return Feet;
        }

        if (bearing is null || AngleTo(Direction, bearing.Value) is not { } angle
                            || AngleTo(OppositeDirection, bearing.Value) is not { } oppositeAngle
                            || angle == oppositeAngle)
        {
            return Math.Max(Feet, opposite);
        }

        return angle < oppositeAngle ? Feet : opposite;
    }

    private static double? AngleTo(string direction, double bearing)
    {
        var index = Array.IndexOf(CompassDirections, direction);
        return index < 0 ? null : GeoMath.AngleBetween(index * 45, bearing);
    }

    public override string ToString() => OppositeFeet is null
        ? $"{Feet:N0}"
        : $"{Feet:N0} {Direction} / {OppositeFeet:N0} {OppositeDirection}";
}
