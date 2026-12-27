using System.Net;
using System.Net.Sockets;

namespace PlcReadBench
{
    /// <summary>コマンドラインの設定。</summary>
    internal sealed class Options
    {
        public const string Usage = """
            使い方: PlcReadBench [PLCのIPアドレス] [オプション]
              --port N      PLC側のポート番号(初期値 8501)
              --rounds N    測定回数。1回につき1セッションと4セッションを1度ずつ測る(初期値 100)
              --warmup N    集計に含めない最初の回数(初期値 5)
              --interval N  測定と測定の間の待ち時間ms(初期値 100)
              --timeout N   応答を待つ時間ms(初期値 3000)
            IPアドレスを省略すると、起動後に入力を求めます。
            """;

        public string Ip { get; private set; } = "";
        public int Port { get; private set; } = 8501;
        public int Rounds { get; private set; } = 100;
        public int Warmup { get; private set; } = 5;
        public int IntervalMs { get; private set; } = 100;
        public int TimeoutMs { get; private set; } = 3000;

        /// <summary>引数を読み取る。誤りがあればArgumentExceptionを投げる</summary>
        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--port": options.Port = Number(args, ref i, 1, 65535); break;
                    case "--rounds": options.Rounds = Number(args, ref i, 1, 100000); break;
                    case "--warmup": options.Warmup = Number(args, ref i, 0, 1000); break;
                    case "--interval": options.IntervalMs = Number(args, ref i, 0, 60000); break;
                    case "--timeout": options.TimeoutMs = Number(args, ref i, 1, 60000); break;
                    default:
                        if (args[i].StartsWith('-') || options.Ip != "")
                        {
                            throw new ArgumentException($"不明な引数です: {args[i]}");
                        }
                        options.SetIp(args[i]);
                        break;
                }
            }
            return options;
        }

        // "1"や"192.168.001.1"のような表記は別のアドレスに解釈されることがあるため受け付けない
        public void SetIp(string text)
        {
            if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != text)
            {
                throw new ArgumentException($"PLCのIPアドレスが正しくありません: {text}");
            }
            Ip = text;
        }

        private static int Number(string[] args, ref int i, int min, int max)
        {
            string name = args[i++];
            if (args.Length <= i || !int.TryParse(args[i], out int value) || value < min || max < value)
            {
                throw new ArgumentException($"{name} は {min}~{max} の整数で指定してください");
            }
            return value;
        }
    }
}
