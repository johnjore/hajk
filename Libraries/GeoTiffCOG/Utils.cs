using GeoTiffCOG.Struture;
using System.Text;

namespace GeoTiffCOG
{
    public static class Utils
    {

        public static void GetXYFromLatLon(Metadata metadata, double latitude, double longitude, out int x, out int y)
        {
            var bbox = new double[] { metadata.PhysicalStartLon, metadata.PhysicalStartLat, metadata.PhysicalEndLon, metadata.PhysicalEndLat };
            var pixelWidth = metadata.Width;
            var pixelHeight = metadata.Height;
            var bboxWidth = bbox[2] - bbox[0];
            var bboxHeight = bbox[3] - bbox[1];

            var widthPct = (longitude - bbox[0]) / bboxWidth;
            var heightPct = (latitude - bbox[1]) / bboxHeight;
            x = (int)(Math.Truncate(pixelWidth * widthPct));
            y = (int)(Math.Truncate(pixelHeight * (1 - heightPct)));
        }

        public static BoundingBox GetBoundingBox(this IEnumerable<GeoPoint> points)
        {
            double xmin = double.MaxValue,
                ymin = double.MaxValue,
                zmin = double.MaxValue,
                xmax = double.MinValue,
                ymax = double.MinValue,
                zmax = double.MinValue;

            foreach (var pt in points)
            {
                xmin = Math.Min(xmin, pt.Longitude);
                xmax = Math.Max(xmax, pt.Longitude);

                ymin = Math.Min(ymin, pt.Latitude);
                ymax = Math.Max(ymax, pt.Latitude);

                zmin = Math.Min(zmin, pt.Elevation ?? double.MaxValue);
                zmax = Math.Max(zmax, pt.Elevation ?? double.MinValue);
            }
            return new BoundingBox(xmin, xmax, ymin, ymax, zmin, zmax);
        }
        public static string CreateMD5(string input)
        {
            // MD5 is only used to derive a stable cache folder name from the URL, not for anything security related
            byte[] inputBytes = Encoding.ASCII.GetBytes(input);
            return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(inputBytes));
        }
    }
}
