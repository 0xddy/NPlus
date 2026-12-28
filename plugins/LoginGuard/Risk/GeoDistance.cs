namespace NetPress.Plugins.LoginGuard.Risk;

/// <summary>WGS84 球面距离（Haversine，单位 km）。</summary>
internal static class GeoDistance
{
    private const double EarthRadiusKm = 6371.0088;

    public static double? Kilometers(double? lat1, double? lon1, double? lat2, double? lon2)
    {
        if (lat1 is null || lon1 is null || lat2 is null || lon2 is null)
        {
            return null;
        }

        if (!double.IsFinite(lat1.Value) || !double.IsFinite(lon1.Value)
            || !double.IsFinite(lat2.Value) || !double.IsFinite(lon2.Value))
        {
            return null;
        }

        var dLat = DegreesToRadians(lat2.Value - lat1.Value);
        var dLon = DegreesToRadians(lon2.Value - lon1.Value);
        var radLat1 = DegreesToRadians(lat1.Value);
        var radLat2 = DegreesToRadians(lat2.Value);

        var sinHalfLat = Math.Sin(dLat / 2.0);
        var sinHalfLon = Math.Sin(dLon / 2.0);
        var a = (sinHalfLat * sinHalfLat) + (Math.Cos(radLat1) * Math.Cos(radLat2) * sinHalfLon * sinHalfLon);
        var c = 2.0 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0.0, 1.0 - a)));
        return EarthRadiusKm * c;
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180.0);
}
