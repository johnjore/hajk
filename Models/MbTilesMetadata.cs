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