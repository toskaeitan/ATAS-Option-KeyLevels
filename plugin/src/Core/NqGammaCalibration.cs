using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TT.Atas.Core
{
    internal sealed class NqGammaCalibration
    {
        private static readonly double[] Weights = { 0, 0.25, 0.5, 0.75, 1 };
        private readonly string _path;
        private readonly SortedDictionary<string, double[]> _scores = new(StringComparer.Ordinal);

        public NqGammaCalibration(string path)
        {
            _path = path;
            try
            {
                var scores = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(path));
                if (scores != null)
                    foreach (var (day, losses) in scores)
                        if (DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out _) && losses?.Length == Weights.Length
                            && losses.All(x => double.IsFinite(x) && x >= 0))
                            _scores[day] = losses;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }

        public static double SelectWeight(SortedDictionary<string, double[]> scores, string day)
        {
            var previous = scores.Where(s => string.CompareOrdinal(s.Key, day) < 0).TakeLast(30).ToArray();
            if (previous.Length < 15) return 0.5;
            int best = 0;
            double minimum = double.PositiveInfinity;
            for (int i = 0; i < Weights.Length; i++)
            {
                double loss = previous.Sum(s => s.Value[i]);
                if (loss >= minimum) continue;
                minimum = loss;
                best = i;
            }
            return Weights[best];
        }

        public double Weight(string day)
        {
            lock (_scores) return SelectWeight(_scores, day);
        }

        public bool HasObservation(string day)
        {
            lock (_scores) return _scores.ContainsKey(day);
        }

        public bool Observe(string day, double anchor, double crossing, double actual)
        {
            if (!double.IsFinite(anchor) || !double.IsFinite(crossing) || !double.IsFinite(actual)) return false;
            lock (_scores)
            {
                if (_scores.ContainsKey(day)) return false;
                _scores[day] = Weights.Select(a => Math.Abs(anchor + a * (crossing - anchor) - actual)).ToArray();
                while (_scores.Count > 120) _scores.Remove(_scores.First().Key);
                string temp = _path + ".tmp";
                try
                {
                    File.WriteAllText(temp, JsonSerializer.Serialize(_scores));
                    File.Move(temp, _path, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return true;
            }
        }
    }
}
