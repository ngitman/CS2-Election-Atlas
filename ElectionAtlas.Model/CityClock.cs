using System;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// The city clock as the game's HUD shows it. The HUD counts the ticks since the city began
    /// (<c>frameIndex - TimeData.m_FirstFrame</c>) on top of the time of day the city began at
    /// (<c>TimeData.m_StartingHour</c> and <c>m_StartingMinutes</c>, 07:00 for a new city). Elapsed ticks alone
    /// run behind the HUD by that starting time.
    /// </summary>
    public static class CityClock
    {
        /// <summary>Ticks in one game day, the game's <c>TimeSystem.kTicksPerDay</c>.</summary>
        public const uint TicksPerDay = 262144;

        private const int kMinutesPerDay = 24 * 60;

        /// <summary>
        /// Ticks counted from midnight of the city's first day: <paramref name="elapsedTicks"/> since the city began,
        /// plus its starting time of day.
        /// </summary>
        public static uint Ticks(uint elapsedTicks, int startingHour, int startingMinutes) =>
            unchecked(elapsedTicks + StartingOffset(startingHour, startingMinutes));

        /// <summary>
        /// The starting time of day in ticks, to the nearest tick (a day doesn't divide into whole-tick minutes).
        /// Out-of-range values wrap into one day.
        /// </summary>
        public static uint StartingOffset(int startingHour, int startingMinutes)
        {
            long minutes = ((long)startingHour * 60 + startingMinutes) % kMinutesPerDay;
            if (minutes < 0) minutes += kMinutesPerDay;
            return (uint)((minutes * TicksPerDay + kMinutesPerDay / 2) / kMinutesPerDay);
        }

        /// <summary>The day <paramref name="ticks"/> falls on, counted from the city's first day (day 0).</summary>
        public static uint Day(uint ticks) => ticks / TicksPerDay;

        /// <summary>
        /// The hour of day <paramref name="day"/> at <paramref name="ticks"/>, from 0 up to 24. Any later day reads 24,
        /// the next midnight.
        /// </summary>
        public static double HourOf(uint day, uint ticks) =>
            Day(ticks) > day ? 24 : ticks % TicksPerDay * (24.0 / TicksPerDay);

        /// <summary>Ticks at <paramref name="hour"/> (0 to 24) on <paramref name="day"/>, to the nearest tick.</summary>
        public static uint TicksAt(uint day, double hour)
        {
            if (double.IsNaN(hour)) throw new ArgumentOutOfRangeException(nameof(hour));
            hour = Math.Max(0, Math.Min(24, hour));
            return unchecked(day * TicksPerDay + (uint)Math.Round(hour / 24.0 * TicksPerDay));
        }
    }
}
