//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
namespace hajk
{
    /// <summary>
    /// Smooths elevation readings and adds up the ascent and descent, ignoring noise.
    /// Every instance has its own totals.
    /// <para>
    /// Known limitation, to be changed only when the user asks: a change of the smoothed elevation that is within the noise band
    /// between two readings is ignored, so a very gentle slope (less than the noise band per reading) is not counted.
    /// </para>
    /// </summary>
    public sealed class ElevationAnalyzer
    {
        private readonly int _smoothingWindow;
        private readonly double _noiseBand;
        private readonly double _minimumGain;

        private readonly Queue<double> _recentElevations = new();
        private double _previousSmoothed = double.NaN;
        private double _gainAccumulator;
        private double _lossAccumulator;

        public double TotalAscent { get; private set; }
        public double TotalDescent { get; private set; }

        /// <param name="smoothingWindow">Number of readings to average</param>
        /// <param name="noiseBand">Changes smaller than this (meters) are ignored</param>
        /// <param name="minimumGain">A climb or descent is only counted once it adds up to this (meters)</param>
        public ElevationAnalyzer(int smoothingWindow = 3, double noiseBand = 0.35, double minimumGain = 4.0)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(smoothingWindow);
            ArgumentOutOfRangeException.ThrowIfNegative(noiseBand);
            ArgumentOutOfRangeException.ThrowIfNegative(minimumGain);

            _smoothingWindow = smoothingWindow;
            _noiseBand = noiseBand;
            _minimumGain = minimumGain;
        }

        /// <summary>
        /// Add a new elevation point, update ascent/descent totals, and return the smoothed elevation.
        /// </summary>
        public double AddElevation(double newElevation)
        {
            if (_recentElevations.Count == _smoothingWindow)
            {
                _recentElevations.Dequeue();
            }

            _recentElevations.Enqueue(newElevation);

            double smoothed = _recentElevations.Average();

            if (double.IsNaN(_previousSmoothed))
            {
                _previousSmoothed = smoothed;
                return smoothed;
            }

            double delta = smoothed - _previousSmoothed;

            if (delta > _noiseBand)
            {
                _gainAccumulator += delta;
                if (_gainAccumulator >= _minimumGain)
                {
                    TotalAscent += _gainAccumulator;
                    _gainAccumulator = 0;
                    _lossAccumulator = 0;
                }
            }
            else if (delta < -_noiseBand)
            {
                _lossAccumulator += -delta;
                if (_lossAccumulator >= _minimumGain)
                {
                    TotalDescent += _lossAccumulator;
                    _lossAccumulator = 0;
                    _gainAccumulator = 0;
                }
            }

            //A change within the noise band is ignored
            _previousSmoothed = smoothed;
            return smoothed;
        }
    }

    /// <summary>
    /// The analyzer for the track that is being recorded. Imported routes and tracks must use their own <see cref="ElevationAnalyzer"/>.
    /// </summary>
    public static class RollingElevationAnalyzer
    {
        private static ElevationAnalyzer _analyzer = new();

        public static double TotalAscent => _analyzer.TotalAscent;
        public static double TotalDescent => _analyzer.TotalDescent;

        /// <summary>
        /// Initialize or reset the analyzer with optional parameters.
        /// </summary>
        public static void Initialize(int smoothingWindow = 3, double noiseBand = 0.35, double minimumGain = 4.0)
        {
            _analyzer = new ElevationAnalyzer(smoothingWindow, noiseBand, minimumGain);
        }

        /// <summary>
        /// Add a new elevation point, update ascent/descent totals, and return smoothed elevation.
        /// </summary>
        public static double AddElevation(double newElevation)
        {
            return _analyzer.AddElevation(newElevation);
        }
    }
}
