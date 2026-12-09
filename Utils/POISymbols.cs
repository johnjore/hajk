//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Serilog;

namespace hajk
{
    /// <summary>A POI symbol, as stored in the GPX file, and the embedded resource name of its icon.</summary>
    public sealed record POISymbol(string Symbol, string Icon);

    /// <summary>
    /// The single source of truth for the POI symbol to icon mapping. To add a symbol, add ONE line to <see cref="Entries"/>.
    /// The icons are embedded resources of the assembly, named like hajk.Images.Tent.png.
    /// </summary>
    public static class POISymbols
    {
        /// <summary>The icon used when the symbol is null or not in the list.</summary>
        public const string DefaultIcon = "hajk.Images.Black-dot.png";

        //The order is the order of the symbol dropdown
        private static readonly IReadOnlyList<POISymbol> Entries =
        [
            new("Drinking Water", "hajk.Images.Drinking-water.png"),
            new("Drinking Water - Tank", "hajk.Images.Water-rain-tank.png"),
            new("Drinking Water - Stream", "hajk.Images.Water-stream.png"),
            new("Campground", "hajk.Images.Tent.png"),
            new("Rogaining", "hajk.Images.RoundFlag.png"),
            new("Man Overboard", "hajk.Images.RoundFlag.png"),
            new("Lodge", "hajk.Images.Cabin.png"),
            new("Flag, Blue", "hajk.Images.FlagBlue.png"),
            new("Waypoint", "hajk.Images.FlagCheck.png"),
            new("Flag", "hajk.Images.Flag.png"),
            new("Dog", "hajk.Images.Dog.png"),
            new("Parking Area", "hajk.Images.Parking.png"),
            new("Picnic Area", "hajk.Images.PicnicArea.png"),
            new("Car", "hajk.Images.Car.png"),
        ];

        //Declared after Entries, which it is built from
        private static readonly Dictionary<string, string> IconBySymbol = BuildLookup();

        /// <summary>All known symbols, in the order of the dropdown.</summary>
        public static IReadOnlyList<POISymbol> All => Entries;

        /// <summary>The icon resource name of a symbol. <see cref="DefaultIcon"/> if the symbol is null or unknown.</summary>
        public static string GetIcon(string? symbol)
        {
            if (symbol != null && IconBySymbol.TryGetValue(symbol, out string? icon))
            {
                return icon;
            }

            return DefaultIcon;
        }

        private static Dictionary<string, string> BuildLookup()
        {
            //Case-insensitive: "waypoint" and "Waypoint" are the same symbol
            Dictionary<string, string> lookup = new(StringComparer.OrdinalIgnoreCase);

            foreach (POISymbol entry in Entries)
            {
                if (!lookup.TryAdd(entry.Symbol, entry.Icon))
                {
                    Log.Warning("POISymbols - Duplicate symbol '{Symbol}' ignored", entry.Symbol);
                }
            }

            return lookup;
        }
    }
}
