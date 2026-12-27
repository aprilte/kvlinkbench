using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PlcReadBench
{
    /// <summary>
    /// PLC(KVX)との上位リンク通信(TCP)を1接続分受け持つ。接続は張ったままにし、
    /// 1接続の中では「要求→応答」を1件ずつ行う。
    /// 測定用のため、再接続と再送は自動で行わない(所要時間に混ざるため)。異常は例外で呼び出し元へ伝える。
    /// </summary>
    internal sealed class PlcSession : IDisposable
    {
        private readonly byte[] _receiveBuffer = new byte[16 * 1024];
        private readonly IPEndPoint _plc;
        private readonly int _timeoutMs;
        private Socket? _socket;

        public string Name { get; }
        public bool IsConnected => _socket != null;
        public int LocalPort => ((IPEndPoint?)_socket?.LocalEndPoint)?.Port ?? 0;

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
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            cts.CancelAfter(_timeoutMs);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(_plc, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw new TimeoutException($"{Name}: 接続できません(応答なし {_timeoutMs}ms)");
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            _socket = socket;
        }

        /// <summary>
        /// デバイスを連続で読み出す(RDS)。異常時は例外を投げる。
        /// 応答の対応が分からなくなるおそれがある場合は、接続も閉じる。
        /// </summary>
        /// <param name="address">データ形式付きの先頭アドレス(例: DM0.D)</param>
        public async Task<string[]> ReadAsync(string address, int count, CancellationToken stopToken)
        {
            Socket socket = _socket ?? throw new InvalidOperationException($"{Name}: 未接続です");
            byte[] command = Encoding.ASCII.GetBytes($"RDS {address} {count}\r");
            string response;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            cts.CancelAfter(_timeoutMs);
            try
            {
                response = await ExchangeAsync(socket, command, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
            {
                // この接続を使い続けると、遅れて届いた応答を次の要求の応答と取り違えるため、必ず閉じる
                Close();
                throw new TimeoutException($"{Name}: {address} 応答なし({_timeoutMs}ms)");
            }
            catch
            {
                Close();
                throw;
            }

            // 異常時は"E0"や"E1"などのエラーコードが返る
            if (response.StartsWith('E'))
            {
                throw new InvalidDataException($"{Name}: {address} PLCのエラー応答 {response}");
            }
            string[] values = response.Split(' ');
            if (values.Length != count)
            {
                throw new InvalidDataException($"{Name}: {address} 件数の不一致(要求{count} 応答{values.Length})");
            }
            return values;
        }

        private async Task<string> ExchangeAsync(Socket socket, byte[] message, CancellationToken token)
        {
            int sent = 0;
            while (sent < message.Length)
            {
                sent += await socket.SendAsync(message.AsMemory(sent), SocketFlags.None, token).ConfigureAwait(false);
            }

            // 応答は分割されて届くことがあるため、終端(CR LF)まで読む
            int length = 0;
            while (length == 0 || _receiveBuffer[length - 1] != (byte)'\n')
            {
                if (length == _receiveBuffer.Length)
                {
                    throw new InvalidDataException($"{Name}: 応答が長すぎます");
                }
                int received = await socket.ReceiveAsync(_receiveBuffer.AsMemory(length), SocketFlags.None, token).ConfigureAwait(false);
                if (received == 0)
                {
                    throw new IOException($"{Name}: PLCから切断されました");
                }
                length += received;
            }
            return Encoding.ASCII.GetString(_receiveBuffer, 0, length).Trim();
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
