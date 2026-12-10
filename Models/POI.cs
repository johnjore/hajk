//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using SQLite;

namespace hajk.Models
{
    /// <summary>
    /// A point of interest (a GPX waypoint), as stored in the POI database.
    /// </summary>
    public class GPXDataPOI
    {
        /// <summary>Autoincremented record ID. 0 until the POI has been saved</summary>
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }

        public string? Name { get; set; }

        public string? Description { get; set; }

        /// <summary>The symbol as written in the GPX file, see <see cref="hajk.POISymbols"/>. <c>null</c> uses the default icon</summary>
        public string? Symbol { get; set; }

        /// <summary>Latitude in degrees</summary>
        public decimal Lat { get; set; }

        /// <summary>Longitude in degrees</summary>
        public decimal Lon { get; set; }
    }
}
