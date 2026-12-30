namespace GestureFlow.Core;

public sealed record RecognitionResult(GestureRule? Rule, double Score, string Message)
{
    public bool IsMatch => Rule is not null;
}

/// <summary>Arc-length resampling and translation/scale normalization. Closed loops support any starting angle and CW/CCW direction.</summary>
public static class GestureRecognizer
{
    public static double PathLength(IReadOnlyList<StrokePoint> points)
    {
        double length = 0;
        for (var i = 1; i < points.Count; i++) length += points[i - 1].DistanceTo(points[i]);
        return length;
    }

    public static RecognitionResult Recognize(IReadOnlyList<StrokePoint> points, IEnumerable<GestureRule> rules, double threshold = 0.8, double minimumLength = 45)
    {
        if (points.Count < 2 || !points.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y)) || PathLength(points) < minimumLength)
            return new(null, 0, "轨迹太短，请画大一些");
        var sample = Normalize(points);
        if (sample.Length == 0) return new(null, 0, "轨迹无效");
        var ranked = rules.Where(r => r.Enabled).Select(r => (Rule: r, Score: CompareNormalized(sample, Normalize(r.Points))))
            .OrderByDescending(r => r.Score).ToArray();
        if (ranked.Length == 0) return new(null, 0, "还没有启用的手势");
        var best = ranked[0];
        if (best.Score < threshold) return new(null, best.Score, "未匹配到手势");
        if (ranked.Length > 1 && best.Score - ranked[1].Score < 0.055)
            return new(null, best.Score, "手势相似，无法确定操作");
        return new(best.Rule, best.Score, best.Rule.Name);
    }

    public static double Similarity(IReadOnlyList<StrokePoint> first, IReadOnlyList<StrokePoint> second)
    {
        // A hand-drawn sample may have a larger gap than a closed template.
        var a = Normalize(first);
        var b = Normalize(second);
        return Math.Max(CompareNormalized(a, b), CompareNormalized(b, a));
    }

    internal static GestureRule? FindConflict(GestureRule candidate, IEnumerable<GestureRule> rules) =>
        rules.FirstOrDefault(r => r.Id != candidate.Id && r.Enabled && Similarity(r.Points, candidate.Points) >= 0.91);

    private static double CompareNormalized(StrokePoint[] first, StrokePoint[] second)
    {
        if (first.Length == 0 || second.Length != first.Length) return 0;
        var direct = DirectScore(first, second);
        if (!IsClosed2DLoop(second, 0.18, 0.45) || !IsClosed2DLoop(first, 0.48, 0.42))
            return direct;
        return Math.Max(direct, ClosedLoopScore(first, second));
    }

    private static double DirectScore(StrokePoint[] first, StrokePoint[] second)
    {
        double sum = 0;
        for (var i = 0; i < first.Length; i++) sum += first[i].DistanceTo(second[i]);
        return Math.Clamp(1 - (sum / first.Length) / 0.7, 0, 1);
    }

    private static bool IsClosed2DLoop(StrokePoint[] normalized, double maxEndGap, double minMinorAxis)
    {
        if (normalized.Length < 8 || normalized[0].DistanceTo(normalized[^1]) > maxEndGap)
            return false;
        double minX = normalized[0].X, maxX = normalized[0].X, minY = normalized[0].Y, maxY = normalized[0].Y;
        for (var i = 1; i < normalized.Length; i++)
        {
            var p = normalized[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        return Math.Min(maxX - minX, maxY - minY) >= minMinorAxis;
    }

    private static double ClosedLoopScore(StrokePoint[] sample, StrokePoint[] template)
    {
        var n = template.Length;
        var loopCount = n - 1; // template[n - 1] coincides with template[0]
        double bestAvgDistance = double.MaxValue;

        for (var shift = 0; shift < loopCount; shift++)
        {
            double cwSum = 0;
            double ccwSum = 0;
            for (var i = 0; i < n; i++)
            {
                var cwIndex = (shift + i) % loopCount;
                var ccwIndex = (shift - i % loopCount + loopCount) % loopCount;
                cwSum += sample[i].DistanceTo(template[cwIndex]);
                ccwSum += sample[i].DistanceTo(template[ccwIndex]);
            }
            var minAvg = Math.Min(cwSum, ccwSum) / n;
            if (minAvg < bestAvgDistance) bestAvgDistance = minAvg;
        }
        return Math.Clamp(1 - bestAvgDistance / 0.7, 0, 1);
    }

    public static StrokePoint[] Normalize(IReadOnlyList<StrokePoint> input)
    {
        const int count = 64;
        if (input.Count < 2 || input.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return [];
        var length = PathLength(input);
        if (length < 0.001 || !double.IsFinite(length)) return [];
        var cumulative = new double[input.Count];
        for (var i = 1; i < input.Count; i++) cumulative[i] = cumulative[i - 1] + input[i - 1].DistanceTo(input[i]);
        var sampled = new StrokePoint[count];
        var segment = 1;
        for (var i = 0; i < count; i++)
        {
            var distance = i * length / (count - 1);
            while (segment < input.Count - 1 && cumulative[segment] < distance) segment++;
            var span = cumulative[segment] - cumulative[segment - 1];
            var t = span < 0.000001 ? 0 : (distance - cumulative[segment - 1]) / span;
            sampled[i] = new(input[segment - 1].X + t * (input[segment].X - input[segment - 1].X), input[segment - 1].Y + t * (input[segment].Y - input[segment - 1].Y));
        }
        var size = Math.Max(sampled.Max(p => p.X) - sampled.Min(p => p.X), sampled.Max(p => p.Y) - sampled.Min(p => p.Y));
        if (size < 0.000001) return [];
        var cx = sampled.Average(p => p.X);
        var cy = sampled.Average(p => p.Y);
        return sampled.Select(p => new StrokePoint((p.X - cx) / size, (p.Y - cy) / size)).ToArray();
    }
}
