using System.Globalization;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Fixed-boundary latency histogram shared by the minute aggregator and the monitoring
/// queries. Storing counts instead of every elapsed value makes P50/P95/P99 estimation
/// O(16) per query, independent of how many requests were logged.
/// </summary>
internal static class ProxyLogHistogram
{
    /// <summary>
    /// Upper bounds in milliseconds. Bucket 0 is &lt;= 1 ms, buckets 1..14 are bounded
    /// by the matching entry below, bucket 15 is &gt; 60000 ms.
    /// </summary>
    internal static readonly double[] BucketUpperBounds =
    [
        1,
        2,
        5,
        10,
        20,
        50,
        100,
        200,
        500,
        1000,
        2000,
        5000,
        10000,
        30000,
        60000,
    ];

    internal const int BucketCount = 16; // 15 bounded buckets + one overflow bucket.

    public static int[] Empty() => new int[BucketCount];

    public static int IndexOf(double elapsedMs)
    {
        if (double.IsNaN(elapsedMs) || elapsedMs <= 0)
            return 0;

        for (var i = 0; i < BucketUpperBounds.Length; i++)
        {
            if (elapsedMs <= BucketUpperBounds[i])
                return i;
        }
        return BucketCount - 1;
    }

    public static string Serialize(int[] counts)
    {
        if (counts.Length != BucketCount)
            throw new ArgumentException(
                "Histogram must contain exactly 16 buckets.",
                nameof(counts)
            );
        return string.Join(',', counts);
    }

    public static int[] Deserialize(string? text)
    {
        var result = Empty();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var parts = text.Split(',');
        for (var i = 0; i < parts.Length && i < BucketCount; i++)
        {
            if (
                int.TryParse(
                    parts[i],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var value
                )
            )
                result[i] = Math.Max(0, value);
        }
        return result;
    }

    public static void MergeInto(int[] target, int[] source)
    {
        for (var i = 0; i < BucketCount; i++)
            target[i] += source[i];
    }

    /// <summary>
    /// Estimate a quantile using linear interpolation inside the bucket that contains the
    /// rank, mirroring Prometheus histogram_quantile semantics closely enough that a
    /// dashboard panel and an alert rule agree on the number.
    /// </summary>
    public static double Quantile(int[] counts, double q)
    {
        if (counts.Length != BucketCount)
            return 0;

        var total = 0L;
        foreach (var count in counts)
            total += count;
        if (total == 0)
            return 0;

        var rank = Math.Clamp(q, 0, 1) * total;
        var cumulative = 0L;
        for (var i = 0; i < BucketCount; i++)
        {
            var next = cumulative + counts[i];
            if (next < rank)
            {
                cumulative = next;
                continue;
            }

            var lower = i == 0 ? 0d : BucketUpperBounds[i - 1];
            var upper = i == BucketCount - 1 ? BucketUpperBounds[^1] * 2 : BucketUpperBounds[i];
            var within = counts[i] == 0 ? 0 : (rank - cumulative) / counts[i];
            return lower + Math.Clamp(within, 0, 1) * (upper - lower);
        }

        return BucketUpperBounds[^1];
    }
}
