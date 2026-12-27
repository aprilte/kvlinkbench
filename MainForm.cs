using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PlcReadBench
{
    /// <summary>測定条件の入力、開始と中断、シングルとマルチの結果を並べた表示を行う画面。</summary>
    internal sealed class MainForm : Form
    {
        private const int SingleColumn = 1;
        private const int MultiColumn = 2;

        private readonly TextBox _ip = new() { Width = 130, Text = "192.168.0.10" };
        private readonly NumericUpDown _port = Number(1, 65535, 8501);
        private readonly RadioButton _single = new() { Text = "シングルセッション", AutoSize = true, Checked = true };
        private readonly RadioButton _multi = new() { Text = "マルチセッション", AutoSize = true };
        private readonly NumericUpDown _sessions = Number(1, DmRange.MaxSessions, 4);
        private readonly NumericUpDown _trials = Number(BenchmarkSettings.Endless, 1000000, 100);
        private readonly NumericUpDown _timeout = Number(10, 60000, 3000);
        private readonly Button _start = new() { Text = "スタート", Size = new Size(110, 34) };
        private readonly Button _stop = new() { Text = "中断", Size = new Size(110, 34), Enabled = false };
        private readonly DataGridView _results = new();
        private readonly Label _status = new() { AutoSize = true, Text = "待機中" };
        private readonly Label _lastNg = new() { AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill, Height = 24 };
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

        private Benchmark? _benchmark;
        private CancellationTokenSource? _cancel;
        private bool _closeWhenStopped;

        public MainForm()
        {
            Text = "PlcReadBench - PLC DM読み出し時間の比較";
            Font = new Font("Yu Gothic UI", 10F);
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(720, 690);
            MinimumSize = new Size(640, 560);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(CreateInputs());
            layout.Controls.Add(Row(_start, _stop));
            layout.Controls.Add(_results);
            layout.Controls.Add(_status);
            layout.Controls.Add(_lastNg);
            Controls.Add(layout);

            SetUpResults();
            _start.Click += async (_, _) => await RunAsync();
            _stop.Click += (_, _) => RequestStop();
            _multi.CheckedChanged += (_, _) => UpdateInputs();
            _timer.Tick += (_, _) => ShowSummary();
            UpdateInputs();
        }

        private static NumericUpDown Number(int min, int max, int value)
        {
            return new NumericUpDown { Minimum = min, Maximum = max, Value = value, Width = 90 };
        }

        private static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            foreach (Control control in controls)
            {
                if (control is not Button)
                {
                    control.Anchor = AnchorStyles.Left;
                }
                row.Controls.Add(control);
            }
            return row;
        }

        private static Label Caption(string text)
        {
            return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };
        }

        private TableLayoutPanel CreateInputs()
        {
            var inputs = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
            inputs.Controls.Add(Caption("PLCのIPアドレス"));
            inputs.Controls.Add(Row(_ip, Caption("  相手ポート"), _port));
            inputs.Controls.Add(Caption("方式"));
            inputs.Controls.Add(Row(_single, _multi, Caption("  分割数(1~10)"), _sessions));
            inputs.Controls.Add(Caption("試行数"));
            inputs.Controls.Add(Row(_trials, Caption("-1: 負荷テスト(中断するまで続ける)")));
            inputs.Controls.Add(Caption("タイムアウト(ms)"));
            inputs.Controls.Add(Row(_timeout));
            return inputs;
        }

        private void SetUpResults()
        {
            _results.Dock = DockStyle.Fill;
            _results.ReadOnly = true;
            _results.AllowUserToAddRows = false;
            _results.AllowUserToDeleteRows = false;
            _results.AllowUserToResizeRows = false;
            _results.RowHeadersVisible = false;
            _results.BackgroundColor = SystemColors.Window;
            _results.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _results.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            _results.ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText;
            _results.Columns.Add("item", "項目");
            _results.Columns.Add("single", "シングルセッション");
            _results.Columns.Add("multi", "マルチセッション");
            _results.Columns[0].FillWeight = 140;
            foreach (DataGridViewColumn column in _results.Columns)
            {
                column.SortMode = DataGridViewColumnSortMode.NotSortable;
            }
            foreach (int c in new[] { SingleColumn, MultiColumn })
            {
                _results.Columns[c].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                _results.Columns[c].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            }

            var items = new List<string> { "接続先", "セッション数", "推定BPS (Mbps)", "デバイス/sec", "試行数 (全範囲の受信完了)", "通信時間/回 全平均 (ms)" };
            items.AddRange(Summary.Percents.Select(p => $"通信時間/回 中央{p}%の平均 (ms)"));
            items.AddRange(Summary.Percents.Select(p => $"応答時間/RDS {p}%ile (ms)"));
            items.Add("NGカウント");
            foreach (string item in items)
            {
                _results.Rows.Add(item, "-", "-");
            }
        }

        private void UpdateInputs()
        {
            bool running = _benchmark != null;
            foreach (Control input in new Control[] { _ip, _port, _single, _multi, _trials, _timeout, _start })
            {
                input.Enabled = !running;
            }
            _sessions.Enabled = !running && _multi.Checked;
            _stop.Enabled = running;
        }

        /// <summary>入力から測定条件を作る。誤りがあれば知らせてnullを返す</summary>
        private BenchmarkSettings? ReadSettings()
        {
            string text = _ip.Text.Trim();
            // "1"や"192.168.001.1"のような表記は別のアドレスに解釈されることがあるため受け付けない
            if (!IPAddress.TryParse(text, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != text)
            {
                ShowInputError(_ip, $"PLCのIPアドレスが正しくありません: {text}");
                return null;
            }
            if (_trials.Value == 0)
            {
                ShowInputError(_trials, "試行数は1以上、または-1(負荷テスト)で入力してください。");
                return null;
            }
            int sessions = _multi.Checked ? (int)_sessions.Value : 1;
            return new BenchmarkSettings(new IPEndPoint(ip, (int)_port.Value), sessions, (int)_trials.Value, (int)_timeout.Value);
        }

        private void ShowInputError(Control input, string message)
        {
            MessageBox.Show(this, message, "入力の確認", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            input.Focus();
        }

        private async Task RunAsync()
        {
            BenchmarkSettings? settings = ReadSettings();
            if (settings == null)
            {
                return;
            }
            string result = "完了";
            using var cancel = new CancellationTokenSource();
            _cancel = cancel;
            var benchmark = new Benchmark(settings);
            _benchmark = benchmark;
            UpdateInputs();
            ShowSummary();
            _timer.Start();
            try
            {
                // 画面の処理が測定時間に混ざらないよう、別スレッドで測る
                await Task.Run(() => benchmark.RunAsync(cancel.Token));
                if (cancel.IsCancellationRequested)
                {
                    result = "中断";
                }
            }
            catch (Exception ex)
            {
                result = "異常終了";
                MessageBox.Show(this, ex.ToString(), "異常終了", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _timer.Stop();
                ShowSummary(result);
                _cancel = null;
                _benchmark = null;
                UpdateInputs();
            }
            if (_closeWhenStopped)
            {
                Close();
            }
        }

        private void RequestStop()
        {
            _stop.Enabled = false;
            _cancel?.Cancel();
        }

        private void ShowSummary(string? result = null)
        {
            if (_benchmark == null)
            {
                return;
            }
            BenchmarkSettings settings = _benchmark.Settings;
            Summary s = _benchmark.GetSummary();
            bool hasData = 0 < s.Completed;
            string Value(double value, string format) => hasData ? value.ToString(format) : "-";

            var values = new List<string>
            {
                settings.Plc.ToString(),
                settings.Sessions.ToString(),
                Value(s.BitsPerSecond / 1e6, "F3"),
                Value(s.DevicesPerSecond, "N0"),
                s.Completed.ToString("N0"),
                Value(s.TrialMean, "F3"),
            };
            int centralRow = values.Count;
            values.AddRange(s.TrialCentralMeans.Select(c => Value(c.Mean, "F3")));
            values.AddRange(s.RequestPercentiles.Select(ms => Value(ms, "F3")));
            values.Add(s.NgCount.ToString("N0"));
            int column = _multi.Checked ? MultiColumn : SingleColumn;
            for (int i = 0; i < values.Count; i++)
            {
                _results[column, i].Value = values[i];
            }
            // 除いた試行がなく全平均と同じ値のときは、グレーで区別する
            for (int i = 0; i < s.TrialCentralMeans.Length; i++)
            {
                bool sameAsMean = hasData && s.TrialCentralMeans[i].Excluded == 0;
                _results[column, centralRow + i].Style.ForeColor = sameAsMean ? Color.DarkGray : Color.Empty;
            }

            bool endless = settings.Trials == BenchmarkSettings.Endless;
            string state = result ?? (endless ? "負荷テスト中" : "測定中");
            string total = endless ? "" : $" / {settings.Trials:N0}";
            _status.Text = $"{state}  実施 {s.Attempts:N0}{total} 回  経過 {(int)s.Elapsed.TotalHours:00}:{s.Elapsed:mm\\:ss}";
            _lastNg.Text = s.LastNg == "" ? "" : $"最後のNG: {s.LastNg}";
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // PLC側に接続を残さないよう、測定を止めて接続を閉じてから終わる
            if (_benchmark != null)
            {
                e.Cancel = true;
                _closeWhenStopped = true;
                RequestStop();
            }
            base.OnFormClosing(e);
        }
    }
}
