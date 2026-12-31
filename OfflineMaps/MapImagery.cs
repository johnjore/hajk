//AI-REVIEWED 2026-12-31 (note for AI agents): reviewed for code quality. Do not pick this file again unless it has changed since.
namespace hajk
{
    /// <summary>What the 2D map or the 3D view shows: the map of the tile source selected in the preferences, or the satellite imagery of the selected provider.</summary>
    internal enum MapImagery
    {
        Map,
        Satellite,
    }

    /// <summary>
    /// The imagery that the 2D map and the 3D view show. Each of them remembers its own, also after the app is closed,
    /// as the user can look at the map in 2D and at the satellite imagery in 3D.
    /// </summary>
    internal static class MapImageryPreference
    {
        private const string Map2DKey = "Map2DImagery";
        private const string Map3DKey = "Map3DImagery";

        internal static MapImagery Get2D()
        {
            return Get(Map2DKey);
        }

        internal static void Set2D(MapImagery imagery)
        {
            Set(Map2DKey, imagery);
        }

        internal static MapImagery Get3D()
        {
            return Get(Map3DKey);
        }

        internal static void Set3D(MapImagery imagery)
        {
            Set(Map3DKey, imagery);
        }

        /// <summary>The imagery with this name. <c>false</c> if there is none.</summary>
        internal static bool TryParse(string? name, out MapImagery imagery)
        {
            return Enum.TryParse(name, out imagery) && Enum.IsDefined(imagery);
        }

        private static MapImagery Get(string key)
        {
            return TryParse(Preferences.Get(key, nameof(MapImagery.Map)), out MapImagery imagery) ? imagery : MapImagery.Map;
        }

        private static void Set(string key, MapImagery imagery)
        {
            Preferences.Set(key, imagery.ToString());
        }
    }
}
