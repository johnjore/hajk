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

        public override bool Equals(object? obj)
        {
            if (obj is not MapTile other)
            {
                return false;
            }

            return ZoomLevel == other.ZoomLevel
                && TileColumn == other.TileColumn
                && TileRow == other.TileRow
                && CreateDate == other.CreateDate
                && Reference == other.Reference
                && TileData.AsSpan().SequenceEqual(other.TileData);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(ZoomLevel, TileColumn, TileRow, CreateDate, Reference);
        }
    }
}