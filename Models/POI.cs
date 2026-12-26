//AI-REVIEWED 2026-12-27 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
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
