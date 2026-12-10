//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using SQLite;

namespace hajk.Models
{
    /// <summary>
    /// A route or a track, as stored in the route database. The column names are the property names.
    /// </summary>
    public class GPXDataRouteTrack
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }                             //Autoincremented record ID number. 0 until saved
        public GPXType GPXType { get; set; }                    //Route or Track
        public string? Name { get; set; }                       //Name of route / track
        public float Distance { get; set; }                     //Calculated distance / length in kilometers
        public int Ascent { get; set; }                         //Calculated ascent in meters
        public int Descent { get; set; }                        //Calculated descent in meters
        public string? Description { get; set; }                //Description of route / track
        public string? GPX { get; set; }                        //Full GPX XML file. Large, see RouteDatabase.GetSummariesAsync
        public string? ImageBase64String { get; set; }          //Thumbnail of route on map. Large, see RouteDatabase.GetSummariesAsync
        public string? NaismithTravelTime { get; set; }         //Travel time as HH:mm. Needed for sorting option
        public float ShenandoahsScale { get; set; }             //Needed for sorting option
        public string? GPXStartLocation { get; set; }           //Route or Track's start location as "latitude,longitude" (invariant culture) - Calculated from GPX
    }

    /// <summary>Stored as a number in the route database, so do not change the values</summary>
    public enum GPXType : uint
    {
        Route = 0,
        Track = 1
    }

    /// <summary>Stored as a number in the preferences, so do not change the values</summary>
    public enum SortOrder : uint
    {
        Ascending = 0,
        Descending = 1
    }
}
