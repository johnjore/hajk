namespace hajk.Models
{
    /// <summary>
    /// The well-known entries of the MBTiles "metadata" table, as typed values.
    /// See https://github.com/mapbox/mbtiles-spec/blob/master/1.3/spec.md
    /// </summary>
    public class MetadataValues
    {
        //MUST
        public string? Name { get; set; }

        /// <summary>Tile image format, e.g. "png".</summary>
        public string? Format { get; set; }

        //SHOULD

        /// <summary>Bounds as "left,bottom,right,top" in WGS 84 degrees.</summary>
        public string? Bounds { get; set; }

        /// <summary>Default view as "longitude,latitude,zoom".</summary>
        public string? Center { get; set; }

        public int? MinZoom { get; set; }

        public int? MaxZoom { get; set; }

        //MAY
        public string? Attribution { get; set; }

        public string? Description { get; set; }

        /// <summary>"overlay" or "baselayer".</summary>
        public string? Type { get; set; }

        public int? Version { get; set; }
    }
}