//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using SQLite;

namespace hajk.Models
{
    /// <summary>
    /// A row of the MBTiles "tiles" table. The table and column names are fixed by the MBTiles specification
    /// (and by databases that already exist on devices), so they are mapped explicitly.
    /// </summary>
    [Table("tiles")]
    public class MapTile
    {
        [PrimaryKey, AutoIncrement, Column("id")]
        public int Id { get; set; }

        [Column("zoom_level")]
        public int ZoomLevel { get; set; }

        [Column("tile_column")]
        public int TileColumn { get; set; }

        /// <summary>The TMS row, as required by MBTiles. Tile servers use the OSM (XYZ) row, see TileCache.OsmToTms().</summary>
        [Column("tile_row")]
        public int TileRow { get; set; }

        /// <summary>The image. It is <c>null</c> when the tile was read without its data (see TileCache.MbTileCache.FindTileInfo()).</summary>
        [Column("tile_data")]
        public byte[]? TileData { get; set; }

        [Column("createDate")]
        public DateTime CreateDate { get; set; }

        /// <summary>
        /// JSON list of the GPX ids using the tile, e.g. [3,17]. Empty for tiles that were only browsed.
        /// See TileReferences.
        /// </summary>
        [Column("reference")]
        public string? Reference { get; set; }
    }
}
