using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public sealed class CityClockTests
    {
        /// <summary>Elapsed ticks for a span of hours and minutes, to the nearest tick.</summary>
        private static uint Elapsed(int hours, int minutes) => CityClock.StartingOffset(hours, minutes);

        [Fact]
        public void ANewCityStartsAtItsStartingTimeNotMidnight()
        {
            // A new city's clock reads 07:00 on its first frame.
            uint ticks = CityClock.Ticks(0, 7, 0);
            Assert.Equal(7, (int)CityClock.HourOf(0, ticks));
            Assert.Equal(7.0, CityClock.HourOf(0, ticks), 3);
        }

        [Fact]
        public void TheHourMatchesTheHudClock()
        {
            // The reported case: the HUD read 10:54 while elapsed ticks alone gave 02:xx. A city that began at 08:00
            // has 2 h 54 min of elapsed ticks at 10:54.
            uint elapsed = Elapsed(2, 54);
            uint ticks = CityClock.Ticks(elapsed, 8, 0);
            Assert.Equal(2, (int)CityClock.HourOf(0, elapsed)); // the old, wrong hour
            Assert.Equal(10, (int)CityClock.HourOf(0, ticks));
            Assert.Equal(54, (int)System.Math.Round(CityClock.HourOf(0, ticks) % 1 * 60));
        }

        [Fact]
        public void TheDayTurnsAtTheHudsMidnight()
        {
            // Started at 07:00: the first midnight comes 17 hours in, not 24.
            uint atMidnight = CityClock.Ticks(CityClock.TicksPerDay - CityClock.StartingOffset(7, 0), 7, 0);
            uint beforeMidnight = atMidnight - 1;
            Assert.Equal(17.0, (CityClock.TicksPerDay - CityClock.StartingOffset(7, 0)) * 24.0 / CityClock.TicksPerDay, 3);
            Assert.Equal(0u, CityClock.Day(beforeMidnight));
            Assert.Equal(1u, CityClock.Day(atMidnight));
            Assert.Equal(24.0, CityClock.HourOf(0, atMidnight));
            Assert.Equal(0.0, CityClock.HourOf(1, atMidnight));
        }

        [Fact]
        public void StartingMinutesCount()
        {
            Assert.Equal(CityClock.TicksPerDay / 2 + CityClock.TicksPerDay / 48, CityClock.StartingOffset(12, 30)); // 136533.33, to the nearest tick
            Assert.Equal(0u, CityClock.StartingOffset(0, 0));
            Assert.Equal(0u, CityClock.StartingOffset(24, 0));
        }

        [Fact]
        public void TicksAtIsTheHourOfThatDay()
        {
            uint ticks = CityClock.TicksAt(3, 18 + 55 / 60.0);
            Assert.Equal(3u, CityClock.Day(ticks));
            Assert.Equal(18.9166, CityClock.HourOf(3, ticks), 3);
            Assert.Equal(4u, CityClock.Day(CityClock.TicksAt(3, 24)));
        }

        [Fact]
        public void PlaybackFollowsTheHudHour()
        {
            // At 10:54 on the HUD the polls are open, so the replay isn't "before polls".
            var play = new ElectionNightPlayback(ElectionNight.ByDistrict(SampleNights.All()[0].Value));
            uint elapsed = Elapsed(2, 54);
            uint ticks = CityClock.Ticks(elapsed, 8, 0);
            play.FollowGameClock(CityClock.HourOf(CityClock.Day(ticks), ticks));
            Assert.False(play.BeforePolls);
            Assert.True(play.IsVoting);
            Assert.Equal(10, play.Hour);
        }
    }
}
