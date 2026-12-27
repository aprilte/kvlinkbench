using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PlcReadBench
{
    /// <summary>測定条件。Trialsが-1なら、止められるまで続ける</summary>
    internal sealed record BenchmarkSettings(IPEndPoint Plc, int Sessions, int Trials, int TimeoutMs)
    {
        public const int Endless = -1;
    }

    internal readonly record struct PercentileStats(double Value, double MeanWithin);

    /// <summary>ある時点の集計。時間の単位はms。Trialは1試行、RequestはRDS 1件の時間</summary>
    internal sealed record Summary(
        long Attempts, long Completed, long NgCount, string LastNg, TimeSpan Elapsed,
        double BitsPerSecond, double DevicesPerSecond,
        double TrialMean, PercentileStats[] Trial, PercentileStats[] Request)
    {
        public static readonly int[] Percents = { 95, 97, 99 };
    }

    /// <summary>
    /// DM0～19999の読み出しを1試行として繰り返し、時間とNGを集計する。
    /// PLCへは読み出し(RDS)だけを行い、書き込みはしない。
    /// </summary>
    internal sealed class Benchmark
    {
        private const int ReconnectDelayMs = 1000;

        private readonly object _lock = new();
        private readonly ReadRequest[][] _requests;
        private readonly TimeHistogram _trialMs = new();
        private readonly TimeHistogram _requestMs = new();
        private readonly Stopwatch _elapsed = new();
        private long _attempts;
        private long _ngCount;
        private string _lastNg = "";
        private long _bytes;

        public BenchmarkSettings Settings { get; }

        public Benchmark(BenchmarkSettings settings)
        {
            Settings = settings;
            _requests = DmRange.Split(settings.Sessions);
        }

        /// <summary>指定の試行数を終えるか、止められるまで測る。NGがあっても続ける</summary>
        public async Task RunAsync(CancellationToken stopToken)
        {
            PlcSession[] sessions = Enumerable.Range(1, Settings.Sessions)
                .Select(n => new PlcSession($"S{n}", Settings.Plc, Settings.TimeoutMs)).ToArray();
            _elapsed.Start();
            try
            {
                for (long i = 0; Settings.Trials == BenchmarkSettings.Endless || i < Settings.Trials; i++)
                {
                    stopToken.ThrowIfCancellationRequested();
                    // 接続の時間は試行の時間に含めない
                    bool[] connected = await Task.WhenAll(sessions.Select(s => ConnectAsync(s, stopToken))).ConfigureAwait(false);
                    if (connected.All(ok => ok))
                    {
                        await TrialAsync(sessions, stopToken).ConfigureAwait(false);
                    }
                    lock (_lock)
                    {
                        _attempts++;
                    }
                    if (sessions.Any(s => !s.IsConnected))
                    {
                        // PLCへ再接続を連続で繰り返さないよう、間をあける
                        await Task.Delay(ReconnectDelayMs, stopToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                // 途中の試行は、試行数にもNGにも数えない
            }
            finally
            {
                _elapsed.Stop();
                foreach (PlcSession session in sessions)
                {
                    session.Dispose();
                }
            }
        }

        private async Task<bool> ConnectAsync(PlcSession session, CancellationToken stopToken)
        {
            if (session.IsConnected)
            {
                return true;
            }
            try
            {
                await session.ConnectAsync(stopToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (IsNg(ex))
            {
                AddNg(ex);
                return false;
            }
        }

        // 最初の送信から、最後の応答の形式を確かめ終えるまでを測る
        private async Task TrialAsync(PlcSession[] sessions, CancellationToken stopToken)
        {
            long start = Stopwatch.GetTimestamp();
            SessionResult?[] results = await Task.WhenAll(
                sessions.Select((s, n) => ReadRangeAsync(s, _requests[n], stopToken))).ConfigureAwait(false);
            double trialMs = ElapsedMs(start);

            // 1件でもNGがあれば全範囲を受信していないため、時間の集計に入れない
            if (results.Any(r => r == null))
            {
                return;
            }
            lock (_lock)
            {
                _trialMs.Add(trialMs);
                foreach (SessionResult result in results.OfType<SessionResult>())
                {
                    _bytes += result.Bytes;
                    foreach (double ms in result.RequestMs)
                    {
                        _requestMs.Add(ms);
                    }
                }
            }
        }

        private sealed record SessionResult(long Bytes, double[] RequestMs);

        /// <summary>1セッション分を順に読む。NGになったら残りは読まず、nullを返す</summary>
        private async Task<SessionResult?> ReadRangeAsync(PlcSession session, ReadRequest[] requests, CancellationToken stopToken)
        {
            var requestMs = new double[requests.Length];
            long bytes = 0;
            try
            {
                for (int i = 0; i < requests.Length; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    bytes += await session.ReadAsync($"DM{requests[i].FirstWord}.D", requests[i].Count, stopToken).ConfigureAwait(false);
                    requestMs[i] = ElapsedMs(start);
                }
                return new SessionResult(bytes, requestMs);
            }
            catch (Exception ex) when (IsNg(ex))
            {
                AddNg(ex);
                return null;
            }
        }

        private static double ElapsedMs(long start)
        {
            return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        }

        // タイムアウト、電文の形式の異常(エラー応答を含む)、切断や接続の失敗
        private static bool IsNg(Exception ex)
        {
            return ex is TimeoutException or InvalidDataException or IOException or SocketException;
        }

        private void AddNg(Exception ex)
        {
            lock (_lock)
            {
                _ngCount++;
                _lastNg = $"{DateTime.Now:HH:mm:ss} {ex.Message}";
            }
        }

        public Summary GetSummary()
        {
            lock (_lock)
            {
                double seconds = _trialMs.Mean * _trialMs.Count / 1000;
                return new Summary(
                    _attempts, _trialMs.Count, _ngCount, _lastNg, _elapsed.Elapsed,
                    seconds == 0 ? 0 : _bytes * 8 / seconds,
                    seconds == 0 ? 0 : _trialMs.Count * DmRange.TotalWords / seconds,
                    _trialMs.Mean, Percentiles(_trialMs), Percentiles(_requestMs));
            }
        }

        private static PercentileStats[] Percentiles(TimeHistogram histogram)
        {
            return Summary.Percents.Select(p =>
            {
                var (value, meanWithin) = histogram.Percentile(p);
                return new PercentileStats(value, meanWithin);
            }).ToArray();
        }
    }
}
