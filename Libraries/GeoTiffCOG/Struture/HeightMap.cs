namespace GeoTiffCOG.Struture
{
    [Serializable()]
    public class HeightMap
    {
        public HeightMap(int width, int height)
        {
            Width = Math.Abs(width);
            Height = Math.Abs(height);
            Coordinates = null;
            Count = width * height;
            Minimum = 15000;
            Maximum = -15000;
        }

        private BoundingBox? _bbox;
        public BoundingBox BoundingBox
        {
            get
            {
                if (_bbox == null)
                {
                    //Logger.Info("Computing bbox...");
                    if (Coordinates == null)
                        throw new InvalidOperationException("Coordinates are not set, so the bounding box cannot be computed.");

                    _bbox = Coordinates.GetBoundingBox();
                }
                return _bbox;
            }
            set
            {
                _bbox = value;
            }
        }

        public IEnumerable<GeoPoint>? Coordinates { get; set; }

        /// <summary>
        /// Coordinate count
        /// </summary>
        public int Count { get; set; }

        public float Minimum { get; set; }
        public float Maximum { get; set; }
        public float Range
        {
            get { return Maximum - Minimum; }
        }

        public int Width { get; private set; }
        public int Height { get; private set; }

        public HeightMap Clone()
        {
            return (HeightMap)this.MemberwiseClone();
        }

    }
}
