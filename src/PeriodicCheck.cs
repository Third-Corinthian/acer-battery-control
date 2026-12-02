using System;

namespace AcerBatteryControl
{
    static class PeriodicCheck
    {
        const int InitialMinutes = 30, FirstIncreaseDay = 3;
        const int Day3Minutes = 45, Day4Minutes = 60, Day5Minutes = 90, Day6Minutes = 120, Day7Minutes = 180;
        static readonly int[] MinutesByDay = { Day3Minutes, Day4Minutes, Day5Minutes, Day6Minutes, Day7Minutes };

        public const int MismatchDelaySeconds = 5, MismatchThrottleSeconds = 60;

        public static int Minutes(TimeSpan stable)
        {
            int index = stable.Days - FirstIncreaseDay;
            return index < 0 ? InitialMinutes : MinutesByDay[Math.Min(index, MinutesByDay.Length - 1)];
        }

        public static string Describe(int minutes, int days)
        {
            string duration = days == 0 ? "less than a day" : days.ToString(Util.Inv) + (days == 1 ? " day" : " days");
            return "every " + minutes.ToString(Util.Inv) + " min (limit stable for " + duration + ")";
        }
    }
}
