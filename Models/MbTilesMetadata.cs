//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using SQLite;

namespace hajk.Models
{
    /// <summary>A row of the MBTiles "metadata" table: a name/value pair.</summary>
    [Table("metadata")]
    public class MbTilesMetadata
    {
        [PrimaryKey, Column("name")]
        public string? Name { get; set; }

        [Column("value")]
        public string? Value { get; set; }
    }
}