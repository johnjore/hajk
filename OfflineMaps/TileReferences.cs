//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using hajk.Models;
using Serilog;
using System.Globalization;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Helpers for the "reference" column of a tile: a JSON list with the ids of the GPX files that use the tile,
    /// e.g. [3,17]. Older versions stored a single id as plain text, e.g. 3. An empty value means a browsing tile.
    /// </summary>
    internal static class TileReferences
    {
        public static List<int> Parse(string? reference)
        {
            var references = new List<int>();
            if (string.IsNullOrWhiteSpace(reference))
            {
                return references;
            }

            //Old format: single id
            if (int.TryParse(reference, NumberStyles.Integer, CultureInfo.InvariantCulture, out int singleId))
            {
                references.Add(singleId);
                return references;
            }

            try
            {
                List<int>? parsed = JsonSerializer.Deserialize<List<int>>(reference);
                if (parsed != null)
                {
                    references.AddRange(parsed);
                }
            }
            catch (JsonException ex)
            {
                Log.Warning(ex, "Unable to parse tile reference '{Reference}'", reference);
            }

            return references;
        }

        public static string Serialize(List<int> references)
        {
            return JsonSerializer.Serialize(references);
        }

        /// <summary>Adds the id to the tile's references. Returns false if it was already there.</summary>
        public static bool Add(MapTile tile, int id)
        {
            List<int> references = Parse(tile.Reference);
            if (references.Contains(id))
            {
                return false;
            }

            references.Add(id);
            tile.Reference = Serialize(references);
            return true;
        }
    }
}