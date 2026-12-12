using System.Globalization;

namespace GeoTiffCOG.Struture
{
    public class FileMetadata : IEquatable<FileMetadata>
    {
        #region Versioning

        /* History
         * 
         *  2.1 : file name are relative to data directory
         *  2.2 : [Metadata regneration required] file format is now mapped to DEMFileDefinition, lat/lon bounds names changed for clarity, file format changed from DEMFileFormat (name + file extenstion)
         */

        public const string FILEMETADATA_VERSION = "2.2";
        #endregion


        public FileMetadata(string filename, DEMFileDefinition fileFormat, string version = FILEMETADATA_VERSION)
        {
            this.Filename = filename;
            this.FileFormat = fileFormat;
            this.Version = version;
        }

        /// <summary>
        /// Marks this metadata as virtual.
        /// Used for GetHeightMap when bbox does not cover DEM tiles.
        /// Virtual metadata data is then used to generate missing heightmaps
        /// </summary>
        public bool VirtualMetadata { get; set; }
        public string Version { get; set; }
        public string Filename { get; set; }
        public int Height { get; set; }
        public int Width { get; set; }
        public double PixelScaleX { get; set; }
        public double PixelScaleY { get; set; }
        /// <summary>
        /// Data point start latitude (used for bbox)
        /// Image may be grid centered, with lat less than data start, but the data resides in the next overlapping tile
        /// </summary>
        public double DataStartLat { get; set; }
        /// <summary>
        /// Data point start longitude (used for bbox)
        /// Image may be grid centered, with long less than data start, but the data resides in the next overlapping tile
        /// </summary>
        public double DataStartLon { get; set; }
        /// <summary>
        /// Data point end latitude (used for bbox)
        /// </summary>
        public double DataEndLat { get; set; }
        /// <summary>
        /// Data point end longitude (used for bbox)
        /// </summary>
        public double DataEndLon { get; set; }
        public int BitsPerSample { get; set; }
        public string WorldUnits { get; set; } = string.Empty;
        public string SampleFormat { get; set; } = string.Empty;
        public string NoDataValue { get; set; } = string.Empty;
        public int ScanlineSize { get; set; }
        /// <summary>
        /// Origin longitude of physical image (for cell centered images this can be offset by 1px)
        /// </summary>
        public double PhysicalStartLon { get; set; }
        ///
        /// Origin latitude of physical image (for cell centered images this can be offset by 1px)
        public double PhysicalStartLat { get; set; }
        public double PhysicalEndLon { get; set; }
        public double PhysicalEndLat { get; set; }
        public double pixelSizeX { get; set; }
        public double pixelSizeY { get; set; }
        public DEMFileDefinition FileFormat { get; set; }
        public float MinimumAltitude { get; set; }
        public float MaximumAltitude { get; set; }

        public float Offset { get; set; }
        public float Scale { get; set; }

        private float _noDataValue;
        private bool _noDataValueSet;

        public float NoDataValueFloat
        {
            get
            {
                if (!_noDataValueSet)
                {
                    _noDataValue = float.Parse(NoDataValue, NumberStyles.Float, CultureInfo.InvariantCulture);
                    _noDataValueSet = true;
                }
                return _noDataValue;
            }
            set
            {
                _noDataValue = value;
                _noDataValueSet = true;
            }
        }


        public override string ToString()
        {
            return $"{System.IO.Path.GetFileName(Filename)}: {BoundingBox}";
        }

        public override bool Equals(object? obj)
        {
            FileMetadata? objTyped = obj as FileMetadata;
            if (objTyped == null)
                return false;

            return this.Equals(objTyped);
        }
        public override int GetHashCode()
        {
            return Path.GetFileName(Filename).GetHashCode();
        }

        public bool Equals(FileMetadata? other)
        {
            if (other is null)
                return false;

            // Same rule as GetHashCode(): compare the file name only (a hash code match alone does not prove equality)
            return string.Equals(Path.GetFileName(Filename), Path.GetFileName(other.Filename), StringComparison.Ordinal);
        }

        private BoundingBox? _boundingBox;
        public BoundingBox BoundingBox
        {
            get
            {
                if (_boundingBox == null)
                {
                    _boundingBox = new BoundingBox(
                                Math.Min(DataStartLon, DataEndLon),
                                Math.Max(DataStartLon, DataEndLon),
                                Math.Min(DataStartLat, DataEndLat),
                                Math.Max(DataStartLat, DataEndLat));
                }
                return _boundingBox;
            }
        }

        public FileMetadata Clone()
        {
            FileMetadata clone = (FileMetadata)this.MemberwiseClone();
            clone.Filename = Guid.NewGuid().ToString();
            clone._boundingBox = null;
            return clone;
        }

    }
}
