using System;

namespace PlcReadBench
{
    /// <summary>
    /// 時間の分布。負荷テストを長時間続けてもメモリーが増えないよう、全データではなく区間ごとの件数と合計を持つ。
    /// 区間の幅は、2.048ms未満で1us、それ以上で値の約0.1%以下。平均は区間に丸めずに求める。
    /// </summary>
    internal sealed class TimeHistogram
    {
        private const int SubBits = 10;
        private readonly long[] _counts = new long[24 << SubBits]; // 約2.3時間まで
        private readonly double[] _sums = new double[24 << SubBits];
        private double _sum;

        public long Count { get; private set; }
        public double Mean => Count == 0 ? 0 : _sum / Count;

        public void Add(double ms)
        {
            ulong us = (ulong)Math.Max(0, ms * 1000);
            int shift = 0;
            while ((2UL << SubBits) <= us >> shift)
            {
                shift++;
            }
            int index = (int)Math.Min((ulong)_counts.Length - 1, ((ulong)shift << SubBits) + (us >> shift));
            _counts[index]++;
            _sums[index] += ms;
            _sum += ms;
            Count++;
        }

        /// <summary>パーセンタイル値(最近順位法)</summary>
        public double Percentile(int percent)
        {
            return Count == 0 ? 0 : Fastest((Count * percent + 99) / 100).Last;
        }

        /// <summary>
        /// 中央値を中心としたpercent%のデータの平均。速い側と遅い側から、(100-percent)/2 %ずつ同じ件数を除く。
        /// 除く件数の端数は切り捨てる。Excludedは片側で除いた件数で、0なら全平均と同じ。
        /// </summary>
        public (double Mean, long Excluded) CentralMean(int percent)
        {
            if (Count == 0)
            {
                return (0, 0);
            }
            long excluded = Count * (100 - percent) / 200;
            double sum = Fastest(Count - excluded).Sum - (excluded == 0 ? 0 : Fastest(excluded).Sum);
            return (sum / (Count - 2 * excluded), excluded);
        }

        // 速い方からrank件(1以上)の合計と、rank件目の値
        private (double Sum, double Last) Fastest(long rank)
        {
            long below = 0;
            double sum = 0;
            int i = 0;
            while (below + _counts[i] < rank)
            {
                below += _counts[i];
                sum += _sums[i];
                i++;
            }
            double value = _sums[i] / _counts[i];
            return (sum + value * (rank - below), value);
        }
    }
}
