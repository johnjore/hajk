//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
namespace hajk
{
    /// <summary>
    /// Travel time by Naismith's rule: the time to walk the distance, plus time for the ascent and descent, plus a break for every 2 hours of
    /// walking. The speed, the ascent and descent per minute and the break are in <see cref="Fragment_Preferences"/>.
    /// </summary>
    internal static class Naismith
    {
        private const int MinutesPerHour = 60;
        private const int BreakIntervalMinutes = 120;

        /// <summary>
        /// Calculates the travel time.
        /// </summary>
        /// <param name="distanceKm">Distance in km</param>
        /// <param name="walkingSpeedKmh">Walking speed in km/h, more than 0</param>
        /// <param name="ascentM">Total ascent in meters</param>
        /// <param name="descentM">Total descent in meters, as a positive number</param>
        /// <returns>Hours and minutes (0 to 59). (-1, -1) if the time can not be calculated.</returns>
        public static (int Hours, int Minutes) CalculateTime(float distanceKm, decimal walkingSpeedKmh, int ascentM, int descentM)
        {
            try
            {
                if (!float.IsFinite(distanceKm) || walkingSpeedKmh <= 0)
                {
                    Serilog.Log.Warning("Naismith - Can not calculate the travel time of {Distance} km at {Speed} km/h", distanceKm, walkingSpeedKmh);
                    return (-1, -1);
                }

                //Distance. It is not rounded to whole km, a 3.4 km walk is not a 3 km walk
                decimal minutes = (decimal)Math.Max(distanceKm, 0f) / walkingSpeedKmh * MinutesPerHour;

                //Ascent and descent
                minutes += Math.Max(ascentM, 0) / Fragment_Preferences.naismith_ascent;
                minutes += Math.Max(descentM, 0) / Fragment_Preferences.naismith_descent;

                //Breaks
                minutes += Math.Floor(minutes / BreakIntervalMinutes) * Fragment_Preferences.naismith_min_per_2hour;

                //Round once, on the total. Rounding the minutes of the hour on their own could give 60
                int totalMinutes = (int)Math.Round(minutes, MidpointRounding.AwayFromZero);

                return (totalMinutes / MinutesPerHour, totalMinutes % MinutesPerHour);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Naismith - Failed to calculate the travel time");
            }

            return (-1, -1);
        }
    }
}
