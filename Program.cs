using System.Diagnostics;
using System.Net;
using System.Text;

namespace PlcReadBench
{
    /// <summary>1回の測定結果。RequestMsはRDS 1件ごとの応答時間</summary>
    internal sealed record Result(double TotalMs, double[] RequestMs);

    /// <summary>
    /// DM0～19999を、TCP 1セッションで読む場合と4セッションに分けて読む場合の所要時間を比べる。
    /// PLCへは読み出し(RDS)だけを行い、書き込みはしない。
    /// </summary>
    internal static class Program
    {
        private const int TotalWords = 20000;   // DM0～19999
        private const int WordsPerValue = 2;    // .Dは1件=2ワード
        private const int ValuesPerRequest = 500; // .Dの1回の上限
        private const int WordsPerRequest = ValuesPerRequest * WordsPerValue;
        private const int RequestCount = TotalWords / WordsPerRequest;
        private const int SplitCount = 4;

        private static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            bool prompted = false;
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // 接続を閉じ、そこまでの結果を出してから終わる
                stop.Cancel();
            };

            int exitCode;
            try
            {
                if (args.Contains("--help") || args.Contains("-h"))
                {
                    Console.WriteLine(Options.Usage);
                    return 0;
                }
                Options options = Options.Parse(args);
                if (options.Ip == "")
                {
                    prompted = true;
                    Console.Write("PLCのIPアドレス: ");
                    options.SetIp(Console.ReadLine()?.Trim() ?? "");
                }
                exitCode = await RunAsync(options, stop.Token);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"{ex.Message}\n\n{Options.Usage}");
                exitCode = 2;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"中止しました: {ex.Message}");
                exitCode = 1;
            }

            // ダブルクリックで起動した場合に、結果を読む前に画面が閉じないようにする
            if (prompted && !Console.IsInputRedirected)
            {
                Console.Write("Enterキーで終了します。");
                Console.ReadLine();
            }
            return exitCode;
        }

        private static async Task<int> RunAsync(Options options, CancellationToken token)
        {
            var plc = new IPEndPoint(IPAddress.Parse(options.Ip), options.Port);
            PlcSession[] sessions = Enumerable.Range(1, SplitCount)
                .Select(n => new PlcSession($"S{n}", plc, options.TimeoutMs)).ToArray();
            try
            {
                await ConnectAsync(sessions, token);
                Console.WriteLine($"PLC {plc} に接続しました。PC側ポート: {string.Join(" ", sessions.Select(s => $"{s.Name}:{s.LocalPort}"))}");
                Console.WriteLine($"DM0~{TotalWords - 1} を RDS .D {ValuesPerRequest}件 x {RequestCount}回で読み出します。");
                Console.WriteLine($"測定 {options.Rounds}回(ほかに慣らし {options.Warmup}回)。Ctrl+C で中断し、そこまでを集計します。");

                PlcSession[] single = { sessions[0] };
                var pairs = new List<(int Round, bool SingleFirst, DateTime Time, Result Single, Result Split)>();
                int failures = 0;
                int consecutiveFailures = 0;

                // 失敗した回は、片方だけが残らないよう組ごと集計から外す
                for (int round = 1 - options.Warmup; round <= options.Rounds && !token.IsCancellationRequested; round++)
                {
                    // 時間帯による偏りを両方へ均等に分けるため、測る順番を毎回入れ替える
                    bool singleFirst = round % 2 != 0;
                    try
                    {
                        await ConnectAsync(sessions, token);
                        DateTime time = DateTime.Now;
                        Result first = await MeasureAsync(singleFirst ? single : sessions, token);
                        await Task.Delay(options.IntervalMs, token);
                        Result second = await MeasureAsync(singleFirst ? sessions : single, token);
                        await Task.Delay(options.IntervalMs, token);
                        consecutiveFailures = 0;
                        if (0 < round)
                        {
                            pairs.Add((round, singleFirst, time, singleFirst ? first : second, singleFirst ? second : first));
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        consecutiveFailures++;
                        Console.WriteLine($"{(round < 1 ? "慣らし" : $"{round}回目")} 失敗: {ex.Message}");
                        if (3 <= consecutiveFailures)
                        {
                            Console.WriteLine("3回続けて失敗したため、測定を打ち切ります。");
                            break;
                        }
                        await Task.Delay(1000, token).ContinueWith(_ => { }, TaskScheduler.Default);
                    }
                    if (0 < round && round % 10 == 0)
                    {
                        Console.WriteLine($"  {round}/{options.Rounds}");
                    }
                }

                if (pairs.Count == 0)
                {
                    Console.WriteLine("集計できる結果がありません。");
                    return 1;
                }
                Report(pairs.Select(p => p.Single).ToList(), pairs.Select(p => p.Split).ToList(), failures);

                string path = Path.GetFullPath($"PlcReadBench_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                var csv = new StringBuilder("round,time,first,single_ms,split4_ms,single_request_avg_ms,split4_request_avg_ms\r\n");
                foreach (var p in pairs)
                {
                    csv.Append($"{p.Round},{p.Time:yyyy-MM-dd HH:mm:ss.fff},{(p.SingleFirst ? "single" : "split4")},{p.Single.TotalMs:F3},{p.Split.TotalMs:F3},{p.Single.RequestMs.Average():F3},{p.Split.RequestMs.Average():F3}\r\n");
                }
                await File.WriteAllTextAsync(path, csv.ToString(), Encoding.UTF8);
                Console.WriteLine($"\n各回の結果: {path}");
                return failures == 0 ? 0 : 1;
            }
            finally
            {
                foreach (PlcSession session in sessions)
                {
                    session.Dispose();
                }
            }
        }

        // 接続の時間は測定に含めない
        private static async Task ConnectAsync(PlcSession[] sessions, CancellationToken token)
        {
            foreach (PlcSession session in sessions.Where(s => !s.IsConnected))
            {
                await session.ConnectAsync(token);
            }
        }

        /// <summary>
        /// 全範囲を、渡されたセッションに連続した番地で等分して同時に読む。最初の送信から、最後の応答を受け取って分割し終えるまでを測る。
        /// </summary>
        private static async Task<Result> MeasureAsync(PlcSession[] sessions, CancellationToken token)
        {
            int perSession = RequestCount / sessions.Length;
            var requestMs = new double[RequestCount];
            long start = Stopwatch.GetTimestamp();
            await Task.WhenAll(sessions.Select((session, s) => ReadRangeAsync(session, s * perSession, perSession, requestMs, token)));
            return new Result(Stopwatch.GetElapsedTime(start).TotalMilliseconds, requestMs);
        }

        private static async Task ReadRangeAsync(PlcSession session, int firstRequest, int count, double[] requestMs, CancellationToken token)
        {
            for (int i = firstRequest; i < firstRequest + count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                await session.ReadAsync($"DM{i * WordsPerRequest}.D", ValuesPerRequest, token).ConfigureAwait(false);
                requestMs[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }

        private static void Report(List<Result> single, List<Result> split, int failures)
        {
            Console.WriteLine($"\n=== 結果 (有効 {single.Count}回, 失敗 {failures}回) 単位: ms ===");
            Console.WriteLine($"{"",-22}{"mean",9}{"median",9}{"min",9}{"max",9}{"p95",9}{"stddev",9}");
            PrintRow("total   1 session", single.Select(r => r.TotalMs));
            PrintRow("total   4 sessions", split.Select(r => r.TotalMs));
            PrintRow("request 1 session", single.SelectMany(r => r.RequestMs));
            PrintRow("request 4 sessions", split.SelectMany(r => r.RequestMs));

            double[] differences = single.Zip(split, (a, b) => a.TotalMs - b.TotalMs).ToArray();
            double mean = differences.Average();
            Console.WriteLine($"\n差(1セッション - 4セッション) 平均: {mean:F3} ms");
            if (30 <= differences.Length)
            {
                // 回数が多いときの正規近似
                double half = 1.96 * StdDev(differences) / Math.Sqrt(differences.Length);
                Console.WriteLine($"  95%信頼区間: {mean - half:F3} ~ {mean + half:F3} ms (0を含む場合、差があるとは言えない)");
            }
            Console.WriteLine($"平均の比(1セッション / 4セッション): {single.Average(r => r.TotalMs) / split.Average(r => r.TotalMs):F2} 倍");
        }

        private static void PrintRow(string name, IEnumerable<double> source)
        {
            double[] v = source.Order().ToArray();
            double median = (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
            double p95 = v[(int)Math.Ceiling(v.Length * 0.95) - 1];
            Console.WriteLine($"{name,-22}{v.Average(),9:F3}{median,9:F3}{v[0],9:F3}{v[^1],9:F3}{p95,9:F3}{StdDev(v),9:F3}");
        }

        // 標本標準偏差(n-1)
        private static double StdDev(double[] v)
        {
            if (v.Length < 2)
            {
                return 0;
            }
            double mean = v.Average();
            return Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Length - 1));
        }
    }
}
