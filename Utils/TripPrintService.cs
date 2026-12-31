using Android.App;
using Android.OS;
using Android.Print;
using Android.Views;
using CoordinateSharp;
using hajk.Data;
using Mapsui.Projections;
using OxyPlot;
using SharpGPX;
using SharpGPX.GPX1_1;
using SkiaSharp;
using System.Globalization;

namespace hajk
{
    /// <summary>Builds a two-page A4 route sheet and submits it to Android's native print framework.</summary>
    internal static class TripPrintService
    {
        private const float A4WidthPoints = 595.276f;
        private const float A4HeightPoints = 841.89f;
        private const float PageMargin = 36f;
        private const float HeaderBottom = 94f;
        private const float MapBottomMargin = 70f;
        private const float ElevationBottomMargin = 145f;
        private const float MapRenderPixelsPerPoint = 2.5f;

        private readonly record struct PageLayout(bool Landscape, float Width, float Height, SKRect MapRect);
        private readonly record struct MagneticDeclination(double Degrees, DateTimeOffset DateLocal);

        public static async Task<bool> PrintAsync(Models.GPXDataRouteTrack record, GpxClass gpx)
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Serilog.Log.Error("TripPrintService - There is no current Android activity");
                return false;
            }

            using var progress = await hajk.Progressbar.OfflineMapProgress.ShowAsync(
                hajk.Progressbar.DownloadStep.PrintMap,
                hajk.Progressbar.DownloadStep.PrintElevation,
                hajk.Progressbar.DownloadStep.PrintPdf);
            progress.StartItem(record.Name);

            // Android PrintAttributes apply to the print job, not individual pages.
            // Use landscape for both pages so the print preview and PDF agree.
            PageLayout layout = CreatePageLayout(true, MapBottomMargin);
            PageLayout elevationLayout = CreatePageLayout(true, ElevationBottomMargin);
            int mapWidthPixels = Math.Max(1, (int)Math.Ceiling(layout.MapRect.Width * MapRenderPixelsPerPoint));
            int mapHeightPixels = Math.Max(1, (int)Math.Ceiling(layout.MapRect.Height * MapRenderPixelsPerPoint));

            DisplayMapItems.PrintMapImage? map = null;
            bool mapReady = await progress.RunAsync(hajk.Progressbar.DownloadStep.PrintMap, async () =>
            {
                progress.Report(hajk.Progressbar.DownloadStep.PrintMap, 2, "Loading saved POIs");
                List<Models.GPXDataPOI> pois;
                try
                {
                    pois = await POIDatabase.GetAllPOIsAsync();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "TripPrintService - Could not load saved POIs; printing the route without them");
                    pois = [];
                }

                // Mapsui preparation, tile loading and bitmap rendering must not occupy the UI thread.
                map = await Task.Run(async () => await DisplayMapItems.CreatePrintMapImageAsync(
                    record, gpx, pois, mapWidthPixels, mapHeightPixels,
                    (percent, message, indeterminate) => progress.Report(
                        hajk.Progressbar.DownloadStep.PrintMap, percent, message, indeterminate)));
                return map != null;
            });
            if (!mapReady || progress.IsCancelled || map == null)
            {
                Serilog.Log.Error("TripPrintService - Failed to render the route map for {Id}", record.Id);
                return false;
            }

            byte[]? elevationPng = null;
            bool elevationReady = await progress.RunAsync(hajk.Progressbar.DownloadStep.PrintElevation, async () =>
            {
                progress.Report(hajk.Progressbar.DownloadStep.PrintElevation, 10, "Preparing elevation data");
                PlotModel? plotModel = await Task.Run(() => GPX.Helpers.CreatePlotModel(gpx));
                progress.Report(hajk.Progressbar.DownloadStep.PrintElevation, 55, "Rendering elevation profile");
                if (plotModel != null)
                {
                    int plotWidthPixels = Math.Max(1, (int)Math.Ceiling(elevationLayout.MapRect.Width * MapRenderPixelsPerPoint));
                    int plotHeightPixels = Math.Max(1, (int)Math.Ceiling(elevationLayout.MapRect.Height * MapRenderPixelsPerPoint));
                    // PlotView is an Android View and must be measured/drawn on the UI thread.
                    elevationPng = await Microsoft.Maui.ApplicationModel.MainThread.InvokeOnMainThreadAsync(
                        () => RenderElevationPlot(activity, plotModel, plotWidthPixels, plotHeightPixels));
                }
                progress.Report(hajk.Progressbar.DownloadStep.PrintElevation, 95, "Elevation profile ready");
                return true;
            });
            if (!elevationReady || progress.IsCancelled)
            {
                return false;
            }

            MagneticDeclination? declination = GetMagneticDeclination(map.Value.CenterLatitude, map.Value.CenterLongitude);
            string pdfPath = Path.Combine(
                activity.CacheDir?.AbsolutePath ?? activity.CacheDir?.Path ?? Path.GetTempPath(),
                $"walkabout-route-{record.Id}-{Guid.NewGuid():N}.pdf");

            try
            {
                bool pdfReady = await progress.RunAsync(hajk.Progressbar.DownloadStep.PrintPdf, async () =>
                {
                    progress.Report(hajk.Progressbar.DownloadStep.PrintPdf, 5, "Opening PDF document");
                    await Task.Run(() => CreatePdf(
                        pdfPath,
                        record,
                        map.Value,
                        elevationPng,
                        declination,
                        layout,
                        elevationLayout,
                        (percent, message) => progress.Report(
                            hajk.Progressbar.DownloadStep.PrintPdf, percent, message)));
                    return true;
                });
                if (!pdfReady || progress.IsCancelled)
                {
                    try { File.Delete(pdfPath); } catch { /* Best-effort cleanup */ }
                    return false;
                }

                PrintAttributes.MediaSize? mediaSize = PrintAttributes.MediaSize.IsoA4?.AsLandscape();

                PrintAttributes attributes = new PrintAttributes.Builder()
                    .SetMediaSize(mediaSize)
                    .SetDuplexMode(PrintAttributes.DuplexMode.LongEdge)
                    .Build();

                PrintManager? printManager = activity.GetSystemService(Android.Content.Context.PrintService) as PrintManager;
                if (printManager == null)
                {
                    File.Delete(pdfPath);
                    return false;
                }

                var adapter = new PdfPrintDocumentAdapter(pdfPath);
                PrintJob? job = printManager.Print(
                    string.IsNullOrWhiteSpace(record.Name) ? "Walkabout route" : record.Name,
                    adapter,
                    attributes);

                if (job == null)
                {
                    File.Delete(pdfPath);
                    adapter.Dispose();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "TripPrintService - Failed to create or open the route print document");
                try { File.Delete(pdfPath); } catch { /* Best-effort cleanup */ }
                return false;
            }
        }

        private static PageLayout CreatePageLayout(bool landscape, float bottomMargin)
        {
            float width = landscape ? A4HeightPoints : A4WidthPoints;
            float height = landscape ? A4WidthPoints : A4HeightPoints;
            var mapRect = new SKRect(
                PageMargin,
                HeaderBottom,
                width - PageMargin,
                height - bottomMargin);

            return new PageLayout(landscape, width, height, mapRect);
        }

        private static byte[] RenderElevationPlot(Activity activity, PlotModel model, int width, int height)
        {
            using var plotView = new OxyPlot.Xamarin.Android.PlotView(activity)
            {
                Model = model,
            };
            plotView.SetBackgroundColor(Android.Graphics.Color.White);

            int widthSpec = Android.Views.View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly);
            int heightSpec = Android.Views.View.MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly);
            plotView.Measure(widthSpec, heightSpec);
            plotView.Layout(0, 0, width, height);

            using var bitmap = Android.Graphics.Bitmap.CreateBitmap(
                width, height, Android.Graphics.Bitmap.Config.Argb8888);
            using var canvas = new Android.Graphics.Canvas(bitmap);
            canvas.DrawColor(Android.Graphics.Color.White);
            plotView.Draw(canvas);

            using var stream = new MemoryStream();
            bitmap.Compress(Android.Graphics.Bitmap.CompressFormat.Png!, 100, stream);
            return stream.ToArray();
        }

        /// <summary>
        /// Uses Android's built-in geomagnetic model at the map centre. The date is the model
        /// evaluation date passed to GeomagneticField, not a date stored in the route.
        /// </summary>
        private static MagneticDeclination? GetMagneticDeclination(double latitude, double longitude)
        {
            try
            {
                DateTimeOffset dateLocal = DateTimeOffset.Now;
                using var field = new Android.Hardware.GeomagneticField(
                    (float)latitude,
                    (float)longitude,
                    0,
                    dateLocal.ToUnixTimeMilliseconds());

                return new MagneticDeclination(field.Declination, dateLocal);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "TripPrintService - Could not calculate magnetic declination");
                return null;
            }
        }

        private static void CreatePdf(
            string path,
            Models.GPXDataRouteTrack record,
            DisplayMapItems.PrintMapImage map,
            byte[]? elevationPng,
            MagneticDeclination? declination,
            PageLayout layout,
            PageLayout elevationLayout,
            Action<int, string>? reportProgress = null)
        {
            using SKDocument document = SKDocument.CreatePdf(path)
                ?? throw new InvalidOperationException("SkiaSharp could not create the PDF document");

            using SKImage mapImage = SKImage.FromEncodedData(map.Png)
                ?? throw new InvalidOperationException("The rendered map image could not be decoded");
            using SKImage? appLogo = LoadAppLogo();

            SKCanvas firstPage = document.BeginPage(layout.Width, layout.Height);
            firstPage.Clear(SKColors.White);
            DrawHeader(firstPage, record.Name, "Route overview", layout, showBrand: true, appLogo: appLogo);
            firstPage.DrawImage(mapImage, layout.MapRect, new SKSamplingOptions(SKFilterMode.Linear));
            string? utmZone = DrawUtmGrid(firstPage, map, layout);
            DrawDistanceMarkers(firstPage, map, layout);
            DrawPoiLabels(firstPage, map, layout);
            DrawProjectionLabel(firstPage, layout, utmZone);
            DrawMapScaleAndNorthReference(firstPage, layout, map, declination);
            DrawMapAttributionOnMap(firstPage, map.Attribution, layout);
            DrawFooter(firstPage, "1 / 2", layout);
            document.EndPage();
            reportProgress?.Invoke(50, "First page created");

            SKCanvas secondPage = document.BeginPage(elevationLayout.Width, elevationLayout.Height);
            secondPage.Clear(SKColors.White);
            DrawHeader(secondPage, record.Name, "Elevation profile", elevationLayout);

            if (elevationPng != null)
            {
                using SKImage profileImage = SKImage.FromEncodedData(elevationPng)
                    ?? throw new InvalidOperationException("The elevation profile image could not be decoded");
                secondPage.DrawImage(profileImage, elevationLayout.MapRect, new SKSamplingOptions(SKFilterMode.Linear));
            }
            else
            {
                DrawText(secondPage, "Elevation data is not available for this route.", PageMargin + 12,
                    elevationLayout.MapRect.MidY, 14, bold: false, maxWidth: elevationLayout.MapRect.Width - 24);
            }

            DrawStatistics(secondPage, record, elevationLayout);
            DrawFooter(secondPage, "2 / 2", elevationLayout);
            document.EndPage();
            reportProgress?.Invoke(90, "Second page created");
            document.Close();
            reportProgress?.Invoke(98, "Finalising PDF");
        }

        private static SKImage? LoadAppLogo()
        {
            try
            {
                using Stream stream = Android.App.Application.Context.Resources!.OpenRawResource(Resource.Drawable.logo);
                return SKImage.FromEncodedData(stream);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "TripPrintService - Could not load the app logo for the print header");
                return null;
            }
        }

        private static void DrawHeader(
            SKCanvas canvas,
            string? routeName,
            string subtitle,
            PageLayout layout,
            bool showBrand = false,
            SKImage? appLogo = null)
        {
            if (showBrand)
            {
                const float logoSize = 25;
                const float logoGap = 7;
                using var brandFont = new SKFont(SKTypeface.Default, 21) { Embolden = true };
                using var brandPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                const string brand = "walkabout";
                float brandWidth = brandFont.MeasureText(brand, brandPaint);
                float logoWidth = appLogo == null ? 0 : logoSize + logoGap;
                float combinedWidth = logoWidth + brandWidth;
                float left = (layout.Width - combinedWidth) / 2;

                if (appLogo != null)
                {
                    SKRect logoRect = new(left, 5, left + logoSize, 5 + logoSize);
                    canvas.DrawImage(appLogo, logoRect, new SKSamplingOptions(SKFilterMode.Linear));
                }

                canvas.DrawText(brand, left + logoWidth, 29, SKTextAlign.Left, brandFont, brandPaint);
            }

            string title = string.IsNullOrWhiteSpace(routeName) ? "Unnamed route" : routeName.Trim();
            if (showBrand)
            {
                DrawText(canvas, title, PageMargin, 53, 15, bold: true, maxWidth: layout.Width - (PageMargin * 2));
            }
            else
            {
                DrawText(canvas, title, PageMargin, 48, 21, bold: true, maxWidth: layout.Width - (PageMargin * 2));
            }
            DrawText(canvas, subtitle, PageMargin, 70, 10, bold: false, color: new SKColor(90, 90, 90));
            using var line = new SKPaint { Color = new SKColor(220, 220, 220), StrokeWidth = 0.8f, IsAntialias = true };
            canvas.DrawLine(PageMargin, 81, layout.Width - PageMargin, 81, line);
        }

        /// <summary>Draws the scale and magnetic reference together in one compact, left-aligned footer row.</summary>
        private static void DrawMapScaleAndNorthReference(
            SKCanvas canvas,
            PageLayout layout,
            DisplayMapItems.PrintMapImage map,
            MagneticDeclination? declination)
        {
            double groundWidth = map.ProjectedWidthMeters * Math.Cos(map.CenterLatitude * Math.PI / 180);
            if (!double.IsFinite(groundWidth) || groundWidth <= 0)
            {
                return;
            }

            double scaleDistance = NiceScaleDistance(groundWidth * 0.2);
            float barWidth = (float)(scaleDistance / groundWidth * layout.MapRect.Width);
            float segmentWidth = barWidth / 4;
            float rowY = layout.MapRect.Bottom + 5;
            float barX = PageMargin + 32;
            const float barHeight = 8;

            DrawText(canvas, "Scale", PageMargin, rowY + 8, 8, bold: true);

            using var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            using var borderPaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 0.65f, IsAntialias = true, Style = SKPaintStyle.Stroke };
            for (int i = 0; i < 4; i++)
            {
                fillPaint.Color = i % 2 == 0 ? SKColors.White : SKColors.Black;
                SKRect segment = new(barX + (i * segmentWidth), rowY, barX + ((i + 1) * segmentWidth), rowY + barHeight);
                canvas.DrawRect(segment, fillPaint);
                canvas.DrawRect(segment, borderPaint);
            }

            // Distance labels remain directly under the alternating scale segments.
            for (int i = 0; i <= 4; i++)
            {
                float labelX = barX + (i * segmentWidth);
                string label = i == 0 ? "0" : FormatDistance(scaleDistance * i / 4);
                DrawCenteredText(canvas, label, labelX, rowY + 19, 6.5f);
            }

            // TN and MN are drawn immediately after the scale. The value and date continue
            // on the same baseline, keeping all legend text together on the left.
            float northX = barX + barWidth + 30;
            float northY = rowY + 20;
            const float northLength = 13;
            using var truePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 1.5f, IsAntialias = true };
            using var magneticPaint = new SKPaint { Color = new SKColor(35, 85, 150), StrokeWidth = 1.5f, IsAntialias = true };

            canvas.DrawLine(northX, northY, northX, northY - northLength, truePaint);
            DrawText(canvas, "TN", northX - 5, northY - northLength - 2, 6, bold: true);

            double angle = declination?.Degrees ?? 0;
            double radians = angle * Math.PI / 180;
            float magneticX = northX + (float)(Math.Sin(radians) * northLength);
            float magneticY = northY - (float)(Math.Cos(radians) * northLength);
            canvas.DrawLine(northX, northY, magneticX, magneticY, magneticPaint);
            DrawText(canvas, "MN", magneticX + 2, magneticY - 1, 6, bold: true, color: new SKColor(35, 85, 150));

            string declinationText = declination.HasValue
                ? $"Declination: {Math.Abs(declination.Value.Degrees):0.0}° {(declination.Value.Degrees < 0 ? "W" : "E")}  ·  {declination.Value.DateLocal:yyyy-MM-dd}"
                : $"Declination unavailable  ·  {DateTime.Now:yyyy-MM-dd}";
            DrawText(canvas, declinationText, northX + 28, rowY + 19, 7.5f,
                maxWidth: layout.Width - northX - 28 - PageMargin);
        }

        private static void DrawDistanceMarkers(SKCanvas canvas, DisplayMapItems.PrintMapImage map, PageLayout layout)
        {
            if (map.DistanceMarkers.Count == 0)
            {
                return;
            }

            using var markerFill = new SKPaint { Color = new SKColor(190, 35, 35), IsAntialias = true, Style = SKPaintStyle.Fill };
            using var markerBorder = new SKPaint { Color = SKColors.White, StrokeWidth = 1.25f, IsAntialias = true, Style = SKPaintStyle.Stroke };
            using var labelFont = new SKFont(SKTypeface.Default, 7.5f) { Embolden = true };
            using var labelPaint = new SKPaint { Color = new SKColor(170, 20, 20), IsAntialias = true };
            using var labelHalo = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f };

            foreach (DisplayMapItems.PrintDistanceMarker marker in map.DistanceMarkers)
            {
                if (!TryGetMapPoint(marker.Longitude, marker.Latitude, map, layout, out SKPoint point))
                {
                    continue;
                }

                canvas.DrawCircle(point, 4.2f, markerFill);
                canvas.DrawCircle(point, 4.2f, markerBorder);

                string label = $"{marker.DistanceMeters / 1000:0} km";
                float width = labelFont.MeasureText(label, labelPaint);
                float labelX = point.X + 6;
                float labelY = point.Y - 3;
                if (labelX + width > layout.MapRect.Right)
                {
                    labelX = point.X - width - 6;
                }
                labelX = Math.Clamp(labelX, layout.MapRect.Left + 2, layout.MapRect.Right - width - 2);
                labelY = Math.Clamp(labelY, layout.MapRect.Top + 8, layout.MapRect.Bottom - 2);

                canvas.DrawText(label, labelX, labelY, SKTextAlign.Left, labelFont, labelHalo);
                canvas.DrawText(label, labelX, labelY, SKTextAlign.Left, labelFont, labelPaint);
            }
        }

        private static void DrawPoiLabels(SKCanvas canvas, DisplayMapItems.PrintMapImage map, PageLayout layout)
        {
            if (map.VisiblePois.Count == 0)
            {
                return;
            }

            List<SKRect> occupied = [];
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var textHalo = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f };

            foreach (Models.GPXDataPOI poi in map.VisiblePois)
            {
                string label = string.IsNullOrWhiteSpace(poi.Name) ? poi.Description?.Trim() ?? string.Empty : poi.Name.Trim();
                if (label.Length == 0 || !TryGetMapPoint((double)poi.Lon, (double)poi.Lat, map, layout, out SKPoint point))
                {
                    continue;
                }

                using var font = new SKFont(SKTypeface.Default, 7);
                float maximumWidth = Math.Min(130, layout.MapRect.Width * 0.4f);
                while (font.MeasureText(label, textPaint) > maximumWidth && font.Size > 5.5f)
                {
                    font.Size -= 0.5f;
                }

                if (font.MeasureText(label, textPaint) > maximumWidth)
                {
                    while (label.Length > 4 && font.MeasureText(label + "…", textPaint) > maximumWidth)
                    {
                        label = label[..^1];
                    }
                    label += "…";
                }

                float labelWidth = font.MeasureText(label, textPaint);
                float labelHeight = font.Size + 4;
                const float padding = 2.5f;
                float rightX = point.X + 7;
                float leftX = point.X - labelWidth - 7;
                float aboveY = point.Y - labelHeight - 7;
                float belowY = point.Y + 7;

                SKRect[] candidates =
                [
                    new SKRect(rightX, aboveY, rightX + labelWidth + (padding * 2), aboveY + labelHeight + (padding * 2)),
                    new SKRect(rightX, belowY, rightX + labelWidth + (padding * 2), belowY + labelHeight + (padding * 2)),
                    new SKRect(leftX - (padding * 2), aboveY, leftX + labelWidth, aboveY + labelHeight + (padding * 2)),
                    new SKRect(leftX - (padding * 2), belowY, leftX + labelWidth, belowY + labelHeight + (padding * 2)),
                ];

                SKRect chosen = candidates.FirstOrDefault(candidate =>
                    candidate.Left >= layout.MapRect.Left
                    && candidate.Top >= layout.MapRect.Top
                    && candidate.Right <= layout.MapRect.Right
                    && candidate.Bottom <= layout.MapRect.Bottom
                    && !occupied.Any(existing => RectanglesIntersect(existing, candidate)));

                if (chosen.IsEmpty)
                {
                    chosen = candidates.FirstOrDefault(candidate =>
                        candidate.Left >= layout.MapRect.Left
                        && candidate.Top >= layout.MapRect.Top
                        && candidate.Right <= layout.MapRect.Right
                        && candidate.Bottom <= layout.MapRect.Bottom);
                }

                if (chosen.IsEmpty)
                {
                    continue;
                }

                occupied.Add(chosen);

                float baselineX = chosen.Left + padding;
                float baselineY = chosen.Bottom - padding - 1;
                canvas.DrawText(label, baselineX, baselineY, SKTextAlign.Left, font, textHalo);
                canvas.DrawText(label, baselineX, baselineY, SKTextAlign.Left, font, textPaint);
            }
        }

        private static bool RectanglesIntersect(SKRect first, SKRect second)
        {
            return first.Left < second.Right
                && first.Right > second.Left
                && first.Top < second.Bottom
                && first.Bottom > second.Top;
        }

        private static bool TryGetMapPoint(
            double longitude,
            double latitude,
            DisplayMapItems.PrintMapImage map,
            PageLayout layout,
            out SKPoint point)
        {
            if (!double.IsFinite(longitude) || !double.IsFinite(latitude)
                || latitude < -85.05112878 || latitude > 85.05112878
                || longitude < -180 || longitude > 180
                || map.MaxX <= map.MinX || map.MaxY <= map.MinY)
            {
                point = SKPoint.Empty;
                return false;
            }

            var (x, y) = SphericalMercator.FromLonLat(longitude, latitude);
            float screenX = layout.MapRect.Left + (float)((x - map.MinX) / (map.MaxX - map.MinX) * layout.MapRect.Width);
            float screenY = layout.MapRect.Bottom - (float)((y - map.MinY) / (map.MaxY - map.MinY) * layout.MapRect.Height);
            point = new SKPoint(screenX, screenY);

            return float.IsFinite(screenX) && float.IsFinite(screenY)
                && screenX >= layout.MapRect.Left && screenX <= layout.MapRect.Right
                && screenY >= layout.MapRect.Top && screenY <= layout.MapRect.Bottom;
        }

        private static double NiceScaleDistance(double targetMeters)
        {
            if (targetMeters <= 0)
            {
                return 100;
            }

            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(targetMeters)));
            double normalized = targetMeters / magnitude;
            double nice = normalized >= 5 ? 5 : normalized >= 2 ? 2 : 1;
            return nice * magnitude;
        }

        private static string FormatDistance(double meters)
        {
            return meters >= 1000
                ? $"{meters / 1000:0.##} km"
                : $"{meters:0} m";
        }

        /// <summary>Draws a UTM grid over the Web Mercator map image and labels northings on the left and eastings along the bottom.</summary>
        private static string? DrawUtmGrid(SKCanvas canvas, DisplayMapItems.PrintMapImage map, PageLayout layout)
        {
            try
            {
                CoordinateSharp.Coordinate centre = new(map.CenterLatitude, map.CenterLongitude);
                UniversalTransverseMercator? zone = centre.UTM;
                if (zone == null || zone.LongZone is < 1 or > 60
                    || map.CenterLatitude < -80 || map.CenterLatitude > 84)
                {
                    // UTM does not cover the polar regions; do not attempt a UTM grid there.
                    return null;
                }

                double minEasting = double.PositiveInfinity;
                double maxEasting = double.NegativeInfinity;
                double minNorthing = double.PositiveInfinity;
                double maxNorthing = double.NegativeInfinity;

                (double X, double Y)[] corners =
                [
                    (map.MinX, map.MinY),
                    (map.MinX, map.MaxY),
                    (map.MaxX, map.MinY),
                    (map.MaxX, map.MaxY),
                ];

                foreach (var corner in corners)
                {
                    var (longitude, latitude) = SphericalMercator.ToLonLat(corner.X, corner.Y);
                    CoordinateSharp.Coordinate coordinate = new(latitude, longitude);
                    UniversalTransverseMercator? position = coordinate.UTM;

                    // Do not force an over-projection into the centre's UTM zone.
                    // Draw the grid only when all map corners already fall in the centre's
                    // UTM zone and hemisphere.
                    if (position == null
                        || position.LongZone != zone.LongZone
                        || (latitude < 0) != (map.CenterLatitude < 0))
                    {
                        Serilog.Log.Debug(
                            "TripPrintService - Skipping UTM grid because map corner {Latitude}, {Longitude} is outside UTM zone {Zone}",
                            latitude, longitude, zone.LongZone);
                        return null;
                    }

                    minEasting = Math.Min(minEasting, position.Easting);
                    maxEasting = Math.Max(maxEasting, position.Easting);
                    minNorthing = Math.Min(minNorthing, position.Northing);
                    maxNorthing = Math.Max(maxNorthing, position.Northing);
                }

                if (!double.IsFinite(minEasting) || !double.IsFinite(maxEasting)
                    || !double.IsFinite(minNorthing) || !double.IsFinite(maxNorthing))
                {
                    return null;
                }

                double spacing = NiceGridSpacing(Math.Max(maxEasting - minEasting, maxNorthing - minNorthing) / 5);
                double firstEasting = Math.Ceiling(minEasting / spacing) * spacing;
                double firstNorthing = Math.Ceiling(minNorthing / spacing) * spacing;

                using var gridPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, 90),
                    StrokeWidth = 0.25f,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                };

                canvas.Save();
                try
                {
                    canvas.ClipRect(layout.MapRect);

                    for (double easting = firstEasting; easting <= maxEasting; easting += spacing)
                    {
                        using var pathBuilder = new SKPathBuilder();
                        bool started = false;
                        for (int i = 0; i <= 16; i++)
                        {
                            double northing = minNorthing + ((maxNorthing - minNorthing) * i / 16);
                            if (!TryProjectUtmPoint(zone, easting, northing, map, layout, out SKPoint point))
                            {
                                started = false;
                                continue;
                            }

                            if (!started)
                            {
                                pathBuilder.MoveTo(point);
                                started = true;
                            }
                            else
                            {
                                pathBuilder.LineTo(point);
                            }
                        }

                        using SKPath path = pathBuilder.Detach();
                        canvas.DrawPath(path, gridPaint);

                        if (TryProjectUtmPoint(zone, easting, minNorthing, map, layout, out SKPoint labelPoint))
                        {
                            DrawGridLabel(canvas, $"E{Math.Round(easting).ToString("000000", CultureInfo.InvariantCulture)}",
                                labelPoint.X, layout.MapRect.Bottom - 3, centred: true);
                        }
                    }

                    for (double northing = firstNorthing; northing <= maxNorthing; northing += spacing)
                    {
                        using var pathBuilder = new SKPathBuilder();
                        bool started = false;
                        for (int i = 0; i <= 16; i++)
                        {
                            double easting = minEasting + ((maxEasting - minEasting) * i / 16);
                            if (!TryProjectUtmPoint(zone, easting, northing, map, layout, out SKPoint point))
                            {
                                started = false;
                                continue;
                            }

                            if (!started)
                            {
                                pathBuilder.MoveTo(point);
                                started = true;
                            }
                            else
                            {
                                pathBuilder.LineTo(point);
                            }
                        }

                        using SKPath path = pathBuilder.Detach();
                        canvas.DrawPath(path, gridPaint);

                        if (TryProjectUtmPoint(zone, minEasting, northing, map, layout, out SKPoint labelPoint))
                        {
                            float baseline = Math.Clamp(labelPoint.Y + 2, layout.MapRect.Top + 7, layout.MapRect.Bottom - 3);
                            DrawGridLabel(canvas, $"N{Math.Round(northing).ToString("0000000", CultureInfo.InvariantCulture)}",
                                layout.MapRect.Left + 3, baseline, centred: false);
                        }
                    }
                }
                finally
                {
                    canvas.Restore();
                }

                return $"{zone.LongZone}{zone.LatZone}";
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "TripPrintService - Could not draw the UTM grid");
                return null;
            }
        }

        private static bool TryProjectUtmPoint(
            UniversalTransverseMercator zone,
            double easting,
            double northing,
            DisplayMapItems.PrintMapImage map,
            PageLayout layout,
            out SKPoint point)
        {
            CoordinateSharp.Coordinate coordinate = UniversalTransverseMercator.ConvertUTMtoLatLong(
                new UniversalTransverseMercator(zone.LatZone.ToString(), zone.LongZone, easting, northing));
            var (x, y) = SphericalMercator.FromLonLat(coordinate.Longitude.ToDouble(), coordinate.Latitude.ToDouble());

            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                point = SKPoint.Empty;
                return false;
            }

            float screenX = layout.MapRect.Left + (float)((x - map.MinX) / (map.MaxX - map.MinX) * layout.MapRect.Width);
            float screenY = layout.MapRect.Bottom - (float)((y - map.MinY) / (map.MaxY - map.MinY) * layout.MapRect.Height);
            point = new SKPoint(screenX, screenY);
            return float.IsFinite(screenX) && float.IsFinite(screenY);
        }

        private static double NiceGridSpacing(double targetMeters)
        {
            if (!double.IsFinite(targetMeters) || targetMeters <= 0)
            {
                return 1000;
            }

            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(targetMeters)));
            double normalized = targetMeters / magnitude;
            double nice = normalized < 1.5 ? 1 : normalized < 3.5 ? 2 : normalized < 7.5 ? 5 : 10;
            return nice * magnitude;
        }

        private static void DrawGridLabel(SKCanvas canvas, string text, float x, float baselineY, bool centred)
        {
            using var font = new SKFont(SKTypeface.Default, 6.5f);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var background = new SKPaint { Color = new SKColor(255, 255, 255, 225), IsAntialias = true };

            float textWidth = font.MeasureText(text, paint);
            float left = centred ? x - (textWidth / 2) - 2 : x - 1;
            float right = centred ? x + (textWidth / 2) + 2 : x + textWidth + 1;
            canvas.DrawRect(new SKRect(left, baselineY - font.Size - 1, right, baselineY + 1), background);
            canvas.DrawText(text, x, baselineY, centred ? SKTextAlign.Center : SKTextAlign.Left, font, paint);
        }

        private static void DrawProjectionLabel(SKCanvas canvas, PageLayout layout, string? utmZone)
        {
            string text = utmZone == null
                ? "Map: EPSG:3857 Web Mercator"
                : $"Map: EPSG:3857 Web Mercator  |  Grid: UTM {utmZone}";

            using var font = new SKFont(SKTypeface.Default, 7);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var background = new SKPaint { Color = new SKColor(255, 255, 255, 225), IsAntialias = true };
            float width = font.MeasureText(text, paint);
            float left = layout.MapRect.Left + 4;
            float top = layout.MapRect.Top + 4;
            canvas.DrawRect(new SKRect(left, top, left + width + 8, top + 13), background);
            canvas.DrawText(text, left + 4, top + 9, SKTextAlign.Left, font, paint);
        }

        private static void DrawCenteredText(SKCanvas canvas, string text, float centerX, float baselineY, float size, bool bold = false)
        {
            using var font = new SKFont(SKTypeface.Default, size) { Embolden = bold };
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            canvas.DrawText(text, centerX, baselineY, SKTextAlign.Center, font, paint);
        }

        private static void DrawStatistics(SKCanvas canvas, Models.GPXDataRouteTrack record, PageLayout layout)
        {
            float top = layout.MapRect.Bottom + 34;
            float columnWidth = (layout.Width - (PageMargin * 2)) / 3;
            DrawStatistic(canvas, "DISTANCE", $"{record.Distance.ToString("N1", CultureInfo.CurrentCulture)} km", PageMargin, top, columnWidth);
            DrawStatistic(canvas, "ASCENT", $"{record.Ascent:N0} m", PageMargin + columnWidth, top, columnWidth);
            DrawStatistic(canvas, "DESCENT", $"{record.Descent:N0} m", PageMargin + (columnWidth * 2), top, columnWidth);
        }

        private static void DrawStatistic(SKCanvas canvas, string label, string value, float left, float top, float width)
        {
            DrawText(canvas, label, left, top, 9, bold: true, color: new SKColor(90, 90, 90), maxWidth: width - 12);
            DrawText(canvas, value, left, top + 25, 18, bold: true, maxWidth: width - 12);
        }

        /// <summary>Draws the required map-provider credit inside the map at the bottom-right, as on the phone map.</summary>
        private static void DrawMapAttributionOnMap(SKCanvas canvas, string attribution, PageLayout layout)
        {
            if (string.IsNullOrWhiteSpace(attribution))
            {
                return;
            }

            using var font = new SKFont(SKTypeface.Default, 6);
            using var fill = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var halo = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.7f,
            };

            float maximumWidth = layout.MapRect.Width * 0.7f;
            while (font.MeasureText(attribution, fill) > maximumWidth && font.Size > 4.5f)
            {
                font.Size -= 0.25f;
            }

            float baseline = layout.MapRect.Bottom - 18;
            canvas.DrawText(attribution, layout.MapRect.Right - 4, baseline, SKTextAlign.Right, font, halo);
            canvas.DrawText(attribution, layout.MapRect.Right - 4, baseline, SKTextAlign.Right, font, fill);
        }

        private static void DrawFooter(SKCanvas canvas, string page, PageLayout layout)
        {
            float baseline = layout.Height - 18;
            DrawText(canvas, $"Walkabout  ·  {page}", layout.Width - 112, baseline, 7,
                color: new SKColor(90, 90, 90), maxWidth: 76);
        }

        private static void DrawText(
            SKCanvas canvas,
            string text,
            float x,
            float y,
            float size,
            bool bold = false,
            SKColor? color = null,
            float maxWidth = 0)
        {
            // SkiaSharp 4 separates font metrics from paint styling. Explicitly use the
            // default typeface: an uninitialised SKFont has an empty typeface in v4.
            using var font = new SKFont(SKTypeface.Default, size)
            {
                Embolden = bold,
            };
            using var paint = new SKPaint
            {
                Color = color ?? SKColors.Black,
                IsAntialias = true,
            };

            if (maxWidth > 0)
            {
                while (font.MeasureText(text, paint) > maxWidth && font.Size > 7)
                {
                    font.Size -= 0.5f;
                }
            }

            canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
        }

        private sealed class PdfPrintDocumentAdapter : PrintDocumentAdapter
        {
            private readonly string _pdfPath;
            private const int PageCount = 2;

            public PdfPrintDocumentAdapter(string pdfPath)
            {
                _pdfPath = pdfPath;
            }

            public override void OnLayout(
                PrintAttributes? oldAttributes,
                PrintAttributes? newAttributes,
                CancellationSignal? cancellationSignal,
                LayoutResultCallback? callback,
                Bundle? extras)
            {
                if (cancellationSignal?.IsCanceled == true)
                {
                    callback?.OnLayoutCancelled();
                    return;
                }

                try
                {
                    PrintDocumentInfo info = new PrintDocumentInfo.Builder(Path.GetFileName(_pdfPath))
                        .SetContentType(PrintContentType.Document)
                        .SetPageCount(PageCount)
                        .Build();
                    callback?.OnLayoutFinished(info, true);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "TripPrintService - Print layout failed");
                    callback?.OnLayoutFailed(ex.Message);
                }
            }

            public override void OnWrite(
                PageRange[]? pages,
                Android.OS.ParcelFileDescriptor? destination,
                CancellationSignal? cancellationSignal,
                WriteResultCallback? callback)
            {
                if (destination == null || callback == null)
                {
                    callback?.OnWriteFailed("The print destination is unavailable");
                    return;
                }

                _ = Task.Run(() =>
                {
                    try
                    {
                        using var input = new FileStream(_pdfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var output = new Java.IO.FileOutputStream(destination.FileDescriptor);
                        byte[] buffer = new byte[81920];

                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (cancellationSignal?.IsCanceled == true)
                            {
                                callback.OnWriteCancelled();
                                return;
                            }

                            output.Write(buffer, 0, read);
                        }

                        output.Flush();
                        callback.OnWriteFinished(pages is { Length: > 0 } ? pages : new[] { new PageRange(0, PageCount - 1) });
                    }
                    catch (System.OperationCanceledException)
                    {
                        callback.OnWriteCancelled();
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Error(ex, "TripPrintService - Writing the print document failed");
                        callback.OnWriteFailed(ex.Message);
                    }
                });
            }

            public override void OnFinish()
            {
                base.OnFinish();
                try
                {
                    File.Delete(_pdfPath);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Debug(ex, "TripPrintService - Could not remove temporary PDF {Path}", _pdfPath);
                }
            }
        }
    }
}
