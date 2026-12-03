using System;
namespace TT.Atas.Core
{
    public static class ChartAdmission
    {
        public static bool IsMinute(string type, string period)
        {
            return string.Equals(type, "TimeFrame", StringComparison.OrdinalIgnoreCase)
                && string.Equals(period, "M1", StringComparison.OrdinalIgnoreCase);
        }
    }
}
