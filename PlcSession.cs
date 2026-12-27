using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlcReadBench
{
    /// <summary>
    /// PLC(KVX)との上位リンク通信(TCP)を1接続分受け持つ。接続は張ったままにし、
    /// 1接続の中では「要求→応答」を1件ずつ行う。
    /// 測定用のため、再接続と再送はここでは行わない(所要時間に混ざるため)。異常は例外で呼び出し元へ伝える。
    /// </summary>
    internal sealed class PlcSession : IDisposable
    {
        private readonly byte[] _receiveBuffer = new byte[16 * 1024];
        private readonly IPEndPoint _plc;
        private readonly int _timeoutMs;
        private Socket? _socket;

        public string Name { get; }
        public bool IsConnected => _socket != null;

        public PlcSession(string name, IPEndPoint plc, int timeoutMs)
        {
            Name = name;
            _plc = plc;
            _timeoutMs = timeoutMs;
        }

        /// <summary>PLCへ接続する。PC側のポートはOSが空いているものを選ぶ</summary>
        public async Task ConnectAsync(CancellationToken stopToken)
        {
            Close();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await WithTimeoutAsync(socket, async () =>
                {
                    await socket.ConnectAsync(_plc).ConfigureAwait(false);
                    return 0;
                }, "接続できません", stopToken).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            _socket = socket;
        }

        /// <summary>
        /// デバイスを連続で読み出し(RDS)、応答の形式を確かめる。異常時は例外を投げる。
        /// 応答の対応が分からなくなるおそれがある場合は、接続も閉じる。
        /// </summary>
        /// <param name="address">データ形式付きの先頭アドレス(例: DM0.D)</param>
        /// <returns>送受信した電文のバイト数</returns>
        public async Task<int> ReadAsync(string address, int count, CancellationToken stopToken)
        {
            Socket socket = _socket ?? throw new InvalidOperationException($"{Name}: 未接続です");
            byte[] command = Encoding.ASCII.GetBytes($"RDS {address} {count}\r");
            int length;
            string? error;
            try
            {
                length = await WithTimeoutAsync(socket, () => ExchangeAsync(socket, command), address, stopToken).ConfigureAwait(false);
                error = ErrorCode(length);
                if (error == null)
                {
                    CheckValues(length, count);
                }
            }
            catch (InvalidDataException ex)
            {
                Close();
                throw new InvalidDataException($"{Name}: {address} {ex.Message}");
            }
            catch
            {
                // 使い続けると、遅れて届いた応答を次の要求の応答と取り違えるため、必ず閉じる
                Close();
                throw;
            }
            if (error != null)
            {
                // 電文としては完結しているため、接続は使い続ける
                throw new InvalidDataException($"{Name}: {address} PLCのエラー応答 {error}");
            }
            return command.Length + length;
        }

        /// <summary>
        /// 通信を行い、時間切れか中断なら例外を投げる。
        /// .NET Framework 4.8のSocketは途中で取り消せないため、Socketを閉じて待ちを終わらせる。
        /// </summary>
        private async Task<int> WithTimeoutAsync(Socket socket, Func<Task<int>> action, string what, CancellationToken stopToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            cts.CancelAfter(_timeoutMs);
            int result = 0;
            try
            {
                using (cts.Token.Register(socket.Dispose))
                {
                    result = await action().ConfigureAwait(false);
                }
            }
            catch (Exception) when (cts.IsCancellationRequested)
            {
                // Socketを閉じたことによる例外。下で時間切れか中断として伝える
            }
            // 通信の完了と同時に時間切れになった場合も、Socketは閉じられているため成功にしない
            if (cts.IsCancellationRequested)
            {
                stopToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"{Name}: {what} 応答なし({_timeoutMs}ms)");
            }
            return result;
        }

        private async Task<int> ExchangeAsync(Socket socket, byte[] message)
        {
            int sent = 0;
            while (sent < message.Length)
            {
                sent += await socket.SendAsync(new ArraySegment<byte>(message, sent, message.Length - sent), SocketFlags.None).ConfigureAwait(false);
            }

            // 応答は分割されて届くことがあるため、終端(CR LF)まで読む
            int length = 0;
            while (length == 0 || _receiveBuffer[length - 1] != (byte)'\n')
            {
                if (length == _receiveBuffer.Length)
                {
                    throw new InvalidDataException("応答が長すぎます");
                }
                var free = new ArraySegment<byte>(_receiveBuffer, length, _receiveBuffer.Length - length);
                int received = await socket.ReceiveAsync(free, SocketFlags.None).ConfigureAwait(false);
                if (received == 0)
                {
                    throw new IOException($"{Name}: PLCから切断されました");
                }
                length += received;
            }
            return length;
        }

        // "E0"や"E1"などのエラー応答なら、そのコードを返す
        private string? ErrorCode(int length)
        {
            return length == 4 && _receiveBuffer[0] == (byte)'E' && IsDigit(_receiveBuffer[1]) && EndsWithCrLf(length)
                ? Encoding.ASCII.GetString(_receiveBuffer, 0, 2) : null;
        }

        /// <summary>「10進数の値を空白1個で区切ってcount件、終端CR LF」であることを確かめる。符号は有無を問わない</summary>
        private void CheckValues(int length, int count)
        {
            if (!EndsWithCrLf(length))
            {
                throw new InvalidDataException("形式の異常(終端がCR LFではない)");
            }
            int end = length - 2;
            int values = 0;
            int i = 0;
            while (true)
            {
                if (i < end && (_receiveBuffer[i] == (byte)'+' || _receiveBuffer[i] == (byte)'-'))
                {
                    i++;
                }
                int digitStart = i;
                while (i < end && IsDigit(_receiveBuffer[i]))
                {
                    i++;
                }
                // 32ビットの値は最大10桁
                bool isNumber = digitStart < i && i - digitStart <= 10;
                if (!isNumber || (i < end && _receiveBuffer[i] != (byte)' '))
                {
                    throw new InvalidDataException($"形式の異常({values + 1}件目が数値ではない)");
                }
                values++;
                if (i == end)
                {
                    break;
                }
                i++;
            }
            if (values != count)
            {
                throw new InvalidDataException($"件数の不一致(要求{count} 応答{values})");
            }
        }

        private bool EndsWithCrLf(int length)
        {
            return 2 <= length && _receiveBuffer[length - 2] == (byte)'\r' && _receiveBuffer[length - 1] == (byte)'\n';
        }

        private static bool IsDigit(byte b)
        {
            return (byte)'0' <= b && b <= (byte)'9';
        }

        private void Close()
        {
            _socket?.Dispose();
            _socket = null;
        }

        /// <summary>接続を閉じる。PLC側に接続を残さないよう、終了時に呼ぶ</summary>
        public void Dispose()
        {
            Close();
        }
    }
}
