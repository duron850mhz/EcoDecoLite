using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;

namespace EcoDecoLite
{
    public class AppConfig
    {
        public string FfmpegPath { get; set; } = "ffmpeg.exe";
        public string OutputDir { get; set; } = "";
        public string BitrateMode { get; set; } = "VBR";
        public string BitrateValue { get; set; } = "2";
        public bool EnableLoudnorm { get; set; } = true;
        public int MaxParallelism { get; set; } = Environment.ProcessorCount;
        public string SoundPath { get; set; } = ""; // 空なら標準通知音
        public bool OpenFolderOnSuccess { get; set; } = true; // 完了時に保存先を開く

        // ウィンドウの位置・サイズ（-1は「未保存＝初回起動」を意味する）
        public int WindowLeft { get; set; } = -1;
        public int WindowTop { get; set; } = -1;
        public int WindowWidth { get; set; } = 480;
        public int WindowHeight { get; set; } = 320;
        public bool WindowMaximized { get; set; } = false;
    }

    public class ConversionError
    {
        public string FilePath { get; set; }
        public string LogMessage { get; set; }
    }

    /// <summary>
    /// エクスプローラーの「自然順（論理順）」に近い並びで文字列を比較する。
    /// 数字部分は桁揃えせず数値として比較するため、"file2" が "file10" より前に来る。
    /// フルパスを比較対象にすれば、フォルダ名 → ファイル名 の順で自然に考慮される。
    /// </summary>
    public sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new NaturalStringComparer();

        public int Compare(string x, string y)
        {
            if (x == null || y == null)
            {
                return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            }

            int ix = 0, iy = 0;
            while (ix < x.Length && iy < y.Length)
            {
                if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                {
                    int sx = ix, sy = iy;
                    while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                    while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                    string numX = x.Substring(sx, ix - sx).TrimStart('0');
                    string numY = y.Substring(sy, iy - sy).TrimStart('0');

                    if (numX.Length != numY.Length)
                    {
                        return numX.Length.CompareTo(numY.Length);
                    }

                    int numCompare = string.CompareOrdinal(numX, numY);
                    if (numCompare != 0)
                    {
                        return numCompare;
                    }
                }
                else
                {
                    int c = char.ToUpperInvariant(x[ix]).CompareTo(char.ToUpperInvariant(y[iy]));
                    if (c != 0)
                    {
                        return c;
                    }
                    ix++; iy++;
                }
            }

            return (x.Length - ix).CompareTo(y.Length - iy);
        }
    }

    public partial class Form1 : Form
    {
        private AppConfig config = new AppConfig();
        private readonly string configPath = "config.json";

        // ffmpegが扱える動画/音声の拡張子のみを対象とする
        private static readonly HashSet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".flv", ".webm", ".m4v", ".ts", ".mpg", ".mpeg", ".3gp",
            ".mp3", ".wav", ".aac", ".flac", ".ogg", ".m4a", ".wma", ".opus"
        };

        private Label lblDropArea;
        private Panel pnlStatus;
        private ProgressBar prgCurrent;
        private Label lblStatus;
        private Button btnSettings;

        public Form1()
        {
            LoadConfig();
            InitializeComponentCustom();
            RestoreWindowBounds();
            CleanOldLogs();

            this.FormClosing += Form1_FormClosing;

            // 埋め込みリソースからアイコンを読み込む
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            // "プロジェクトのデフォルトネームスペース.app.ico" の形式で指定します
            using (var stream = assembly.GetManifestResourceStream(this.GetType(), "app.ico"))
            {
                if (stream != null)
                {
                    this.Icon = new System.Drawing.Icon(stream);
                }
            }
        }

        private void InitializeComponentCustom()
        {
            this.Text = "EcoDeco Lite (.NET)";
            this.Size = new System.Drawing.Size(480, 320);
            this.AllowDrop = true;
            this.StartPosition = FormStartPosition.CenterScreen;

            // これ以上小さくはできない下限サイズ（状態表示パネルとドロップ領域が
            // 最低限のスペースを保てる大きさ）
            this.MinimumSize = new System.Drawing.Size(360, 265);

            lblDropArea = new Label
            {
                Text = "ここに動画/音声ファイル・フォルダを\nドラッグ＆ドロップ",
                Dock = DockStyle.Fill,
                TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
                BorderStyle = BorderStyle.FixedSingle
            };

            // 進捗・ステータス・設定ボタンは高さ固定のパネルにまとめ、
            // フォームを大きくしてもここは伸びず、ドロップ領域だけが広がるようにする
            pnlStatus = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 100, // prgCurrent(20) + lblStatus(40) + btnSettings(40)
                AutoSize = false
            };

            prgCurrent = new ProgressBar { Dock = DockStyle.Top, Height = 20, Style = ProgressBarStyle.Continuous };
            lblStatus = new Label { Text = "待機中", Dock = DockStyle.Top, Height = 40, TextAlign = System.Drawing.ContentAlignment.MiddleLeft };
            btnSettings = new Button { Text = "⚙ 設定", Dock = DockStyle.Bottom, Height = 40 };
            btnSettings.Click += BtnSettings_Click;

            // パネル内は元と同じ積み順（上からprgCurrent, lblStatus、下にbtnSettings）
            pnlStatus.Controls.Add(lblStatus);
            pnlStatus.Controls.Add(prgCurrent);
            pnlStatus.Controls.Add(btnSettings);

            this.DragEnter += Form1_DragEnter;
            this.DragDrop += Form1_DragDrop;

            // Fill(lblDropArea)は残り領域を埋めるので最後に追加する
            this.Controls.Add(pnlStatus);
            this.Controls.Add(lblDropArea);
        }

        /// <summary>
        /// 保存されていたウィンドウの位置・サイズ・最大化状態を復元する。
        /// 画面構成が変わって画面外に出てしまう場合は、見える位置に補正する。
        /// </summary>
        private void RestoreWindowBounds()
        {
            // WindowWidth/Height は既定値(480x320)があるので常に何らかの値が入っているが、
            // Leftが-1のまま（＝一度も保存されていない＝初回起動）ならCenterScreenの初期表示に任せる
            if (config.WindowLeft == -1 && config.WindowTop == -1)
            {
                return;
            }

            var savedBounds = new System.Drawing.Rectangle(
                config.WindowLeft, config.WindowTop, config.WindowWidth, config.WindowHeight);

            this.StartPosition = FormStartPosition.Manual;
            this.Bounds = FixBoundsToVisibleScreen(savedBounds);

            if (config.WindowMaximized)
            {
                this.WindowState = FormWindowState.Maximized;
            }
        }

        /// <summary>
        /// 保存された矩形が、現在接続されているどの画面にもかからない場合
        /// （外部モニタを外した後など）に、見える位置・サイズへ補正する。
        /// </summary>
        private static System.Drawing.Rectangle FixBoundsToVisibleScreen(System.Drawing.Rectangle bounds)
        {
            // 極端に小さい/壊れた値が保存されていた場合の保険
            if (bounds.Width < 200) bounds.Width = 480;
            if (bounds.Height < 200) bounds.Height = 320;

            bool intersectsAnyScreen = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds));
            Screen targetScreen = intersectsAnyScreen
                ? Screen.FromRectangle(bounds)
                : (Screen.PrimaryScreen ?? Screen.AllScreens[0]);

            System.Drawing.Rectangle workArea = targetScreen.WorkingArea;

            int width = Math.Min(bounds.Width, workArea.Width);
            int height = Math.Min(bounds.Height, workArea.Height);

            int left = bounds.Left;
            int top = bounds.Top;

            if (left + width > workArea.Right) left = workArea.Right - width;
            if (top + height > workArea.Bottom) top = workArea.Bottom - height;
            if (left < workArea.Left) left = workArea.Left;
            if (top < workArea.Top) top = workArea.Top;

            return new System.Drawing.Rectangle(left, top, width, height);
        }

        /// <summary>
        /// 終了時にウィンドウの位置・サイズ・最大化状態を保存する。
        /// 最小化していた場合も「最小化する前の通常サイズ」を保存する（最小化状態自体は保存しない）。
        /// </summary>
        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            System.Drawing.Rectangle bounds = (this.WindowState == FormWindowState.Normal)
                ? this.Bounds
                : this.RestoreBounds; // 最大化・最小化中でも「通常時の矩形」が取れる

            config.WindowLeft = bounds.Left;
            config.WindowTop = bounds.Top;
            config.WindowWidth = bounds.Width;
            config.WindowHeight = bounds.Height;

            // 最小化して閉じた場合は「最小化状態」を保存する意味がないので、
            // 最大化していたかどうかだけを見る（最小化時にWindowState==Minimizedは対象外）
            config.WindowMaximized = (this.WindowState == FormWindowState.Maximized);

            SaveConfig();
        }

        private void Form1_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private async void Form1_DragDrop(object sender, DragEventArgs e)
        {
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null || files.Length == 0) return;

            var targetFiles = new List<string>();
            foreach (var path in files)
            {
                if (Directory.Exists(path))
                    targetFiles.AddRange(Directory.GetFiles(path, "*.*", SearchOption.AllDirectories)
                        .Where(IsSupportedFile));
                else if (File.Exists(path) && IsSupportedFile(path))
                    targetFiles.Add(path);
            }

            if (targetFiles.Count == 0)
            {
                MessageBox.Show(
                    "対応する動画/音声ファイルが見つかりませんでした。",
                    "対象なし", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // フルパスで自然順ソート。フォルダごと投げた場合はフォルダ名の部分も
            // パスに含まれるため、フォルダ名→ファイル名の順で考慮した並びになる
            targetFiles = targetFiles.OrderBy(f => f, NaturalStringComparer.Instance).ToList();

            this.AllowDrop = false;
            lblStatus.Text = "ffmpeg を確認中...";

            if (!await CheckFfmpegAvailableAsync())
            {
                MessageBox.Show(
                    $"ffmpeg が見つからないか、実行できませんでした。\n\n設定されているパス:\n{config.FfmpegPath}\n\n" +
                    "「⚙ 設定」から正しい ffmpeg.exe のパスを指定してください。",
                    "ffmpeg が見つかりません", MessageBoxButtons.OK, MessageBoxIcon.Error);
                lblStatus.Text = "待機中";
                this.AllowDrop = true;
                return;
            }

            await ProcessFilesAsync(targetFiles);
            this.AllowDrop = true;
        }

        private static bool IsSupportedFile(string path)
        {
            return SupportedExtensions.Contains(Path.GetExtension(path));
        }

        /// <summary>
        /// config.FfmpegPath が実際に実行可能かを確認する（"-version" を実行してみる）。
        /// </summary>
        private Task<bool> CheckFfmpegAvailableAsync()
        {
            return Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = config.FfmpegPath,
                        Arguments = "-version",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    using (Process proc = Process.Start(psi))
                    {
                        bool exited = proc.WaitForExit(3000);
                        return exited && proc.ExitCode == 0;
                    }
                }
                catch
                {
                    // ファイルが存在しない／実行権限がない等、全て「利用不可」扱い
                    return false;
                }
            });
        }

        private async Task ProcessFilesAsync(List<string> files)
        {
            int total = files.Count;
            int completed = 0;

            // ファイルごとの変換進捗（0.0〜1.0）。完了したファイルはここから取り除き、
            // completed のカウントに一本化する
            var progressMap = new ConcurrentDictionary<string, double>();

            // 論理プロセッサ数を上限とする並列設定
            int actualParallelism = Math.Min(config.MaxParallelism, Environment.ProcessorCount);

            // prgCurrent: ffmpegの出力する time= を実際に解析して積み上げた「全体の変換進捗」。
            // 並列実行中の各ファイルの途中経過も加味するので、ファイルが完了するまで
            // 動かない・意味不明、ということがなく「今どのくらい進んでいるか」が連続的に見える
            const int ProgressResolution = 1000;
            prgCurrent.Maximum = ProgressResolution;
            prgCurrent.Value = 0;

            // 最初の1件が完了するまで無反応にならないよう、開始時点で即座に表示を更新
            lblStatus.Text = $"0 / {total} ファイル完了（全体 0%）";

            // スレッドセーフなエラーログ蓄積コレクション
            var errorList = new ConcurrentBag<ConversionError>();

            var options = new ParallelOptions { MaxDegreeOfParallelism = actualParallelism };

            // バッチ処理開始時刻をログファイル名に使用 (yyyymmdd_hhmmss) 兼 残り時間推定用
            DateTime batchStartTime = DateTime.Now;
            string batchTimeStamp = batchStartTime.ToString("yyyyMMdd_HHmmss");

            void UpdateUi()
            {
                double aggregate = completed + progressMap.Values.Sum();
                double overallFraction = total > 0 ? Math.Min(1.0, aggregate / total) : 0;

                prgCurrent.Value = (int)(overallFraction * ProgressResolution);

                // 進捗バーが「今どのくらい進んだか」を担うので、
                // ステータス欄は別の情報＝「あとどれくらいで終わりそうか」を出す
                string etaText;
                if (overallFraction < 0.03)
                {
                    // 序盤は経過時間が短すぎて推定がブレるので出さない
                    etaText = "残り時間を計算中...";
                }
                else
                {
                    TimeSpan elapsed = DateTime.Now - batchStartTime;
                    TimeSpan estimatedTotal = TimeSpan.FromSeconds(elapsed.TotalSeconds / overallFraction);
                    TimeSpan remaining = estimatedTotal - elapsed;
                    if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                    etaText = $"残り目安 {FormatRemaining(remaining)}";
                }

                lblStatus.Text = $"{completed} / {total} ファイル完了（全体 {overallFraction:P0}）・ {etaText}";
            }

            await Parallel.ForEachAsync(files, options, async (file, ct) =>
            {
                // ffmpegの time= を解析するたびに呼ばれる。全体進捗バーへ反映する
                void OnFileProgress(double fraction)
                {
                    progressMap[file] = fraction;
                    this.BeginInvoke(new Action(UpdateUi));
                }

                var error = await ConvertToMp3Async(file, OnFileProgress);
                if (error != null)
                {
                    errorList.Add(error);
                }

                progressMap.TryRemove(file, out _);
                Interlocked.Increment(ref completed);

                this.Invoke(new Action(UpdateUi));
            });

            // --- 後処理 ---
            if (errorList.IsEmpty)
            {
                // 成功時：指定音声を鳴らしてダイアログなしで終了
                PlayFinishSound();

                if (config.OpenFolderOnSuccess && !string.IsNullOrWhiteSpace(config.OutputDir) && Directory.Exists(config.OutputDir))
                {
                    Process.Start("explorer.exe", config.OutputDir);
                }

                Application.Exit();
            }
            else
            {
                // エラー発生時：\log フォルダに保存する
                string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log");
                Directory.CreateDirectory(logDir);

                string logFilePath = Path.Combine(logDir, $"{batchTimeStamp}_error.log");
                var logLines = new List<string> { $"=== 変換エラーログ [{DateTime.Now}] ===", "" };

                foreach (var err in errorList)
                {
                    logLines.Add($"【ファイル】: {err.FilePath}");
                    logLines.Add(err.LogMessage);
                    logLines.Add(new string('-', 50));
                }

                File.WriteAllLines(logFilePath, logLines);

                // 件数だけ通知し、詳細はダイアログ内に埋め込まず外部アプリで開く
                // （MessageBoxはスクロールできず、大量エラー時に下が見えなくなるため）
                MessageBox.Show(
                    $"{errorList.Count} 件のファイルで変換エラーが発生しました。\nログファイルを開きます。",
                    "変換完了（一部エラーあり）", MessageBoxButtons.OK, MessageBoxIcon.Error);

                OpenLogFile(logFilePath);
            }
        }

        /// <summary>
        /// .log の関連付けアプリ（通常はメモ帳）でログファイルを開く。
        /// 関連付けが無い等で失敗した場合は、エクスプローラーでファイルを選択状態にする。
        /// </summary>
        private void OpenLogFile(string logFilePath)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = logFilePath,
                    UseShellExecute = true // シェルの関連付けに従って開く（.log→メモ帳など）
                });
            }
            catch
            {
                try
                {
                    Process.Start("explorer.exe", $"/select,\"{logFilePath}\"");
                }
                catch { /* それも失敗したら諦める */ }
            }
        }

        private static readonly Regex DurationRegex = new Regex(
            @"Duration:\s*(\d{2}):(\d{2}):(\d{2})\.(\d{2})", RegexOptions.Compiled);
        private static readonly Regex TimeRegex = new Regex(
            @"time=\s*(\d{2}):(\d{2}):(\d{2})\.(\d{2})", RegexOptions.Compiled);

        private static TimeSpan ParseFfmpegTimeMatch(Match m)
        {
            int hours = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int minutes = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int seconds = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            int centiseconds = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            return new TimeSpan(0, hours, minutes, seconds, centiseconds * 10);
        }

        /// <summary>
        /// 1ファイルをmp3へ変換する。ffmpegの標準エラー出力を1行ずつ読みながら
        /// "Duration:"（総尺）と "time="（現在位置）を解析し、0.0〜1.0の進捗をonProgressへ通知する。
        /// </summary>
        private Task<ConversionError> ConvertToMp3Async(string inputFile, Action<double> onProgress)
        {
            return Task.Run(() =>
            {
                try
                {
                    string outDir = string.IsNullOrWhiteSpace(config.OutputDir)
                        ? Path.GetDirectoryName(inputFile)
                        : config.OutputDir;

                    Directory.CreateDirectory(outDir);
                    string outputFile = Path.Combine(outDir, Path.GetFileNameWithoutExtension(inputFile) + ".mp3");

                    string audioFilter = config.EnableLoudnorm ? "-af loudnorm=I=-16:TP=-1.5:LRA=11" : "";
                    string bitrateArg = config.BitrateMode == "VBR"
                        ? $"-q:a {config.BitrateValue}"
                        : $"-b:a {config.BitrateValue}";

                    string args = $"-y -i \"{inputFile}\" {audioFilter} -c:a libmp3lame {bitrateArg} \"{outputFile}\"";

                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = config.FfmpegPath,
                        Arguments = args,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardError = true
                    };

                    var logBuilder = new StringBuilder();
                    TimeSpan? duration = null;

                    using (Process proc = Process.Start(psi))
                    {
                        string line;
                        while ((line = proc.StandardError.ReadLine()) != null)
                        {
                            logBuilder.AppendLine(line);

                            if (duration == null)
                            {
                                Match dm = DurationRegex.Match(line);
                                if (dm.Success)
                                {
                                    duration = ParseFfmpegTimeMatch(dm);
                                }
                            }

                            if (duration != null && duration.Value.TotalSeconds > 0)
                            {
                                Match tm = TimeRegex.Match(line);
                                if (tm.Success)
                                {
                                    TimeSpan current = ParseFfmpegTimeMatch(tm);
                                    double fraction = Math.Max(0.0, Math.Min(1.0,
                                        current.TotalSeconds / duration.Value.TotalSeconds));
                                    onProgress?.Invoke(fraction);
                                }
                            }
                        }

                        proc.WaitForExit();

                        if (proc.ExitCode != 0 || !File.Exists(outputFile))
                        {
                            return new ConversionError
                            {
                                FilePath = inputFile,
                                LogMessage = $"ExitCode: {proc.ExitCode}\nFFmpeg Log:\n{logBuilder}"
                            };
                        }
                    }

                    onProgress?.Invoke(1.0);
                }
                catch (Exception ex)
                {
                    return new ConversionError
                    {
                        FilePath = inputFile,
                        LogMessage = $"例外エラー: {ex.Message}"
                    };
                }

                return null; // 成功
            });
        }

        /// <summary>
        /// TimeSpanを「1時間23分」「4分5秒」「12秒」のような簡易表記に整形する。
        /// </summary>
        private static string FormatRemaining(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
            {
                return $"{(int)ts.TotalHours}時間{ts.Minutes}分";
            }
            if (ts.TotalMinutes >= 1)
            {
                return $"{(int)ts.TotalMinutes}分{ts.Seconds}秒";
            }
            return $"{Math.Max(1, ts.Seconds)}秒";
        }

        private void PlayFinishSound()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(config.SoundPath) && File.Exists(config.SoundPath))
                {
                    using (SoundPlayer player = new SoundPlayer(config.SoundPath))
                    {
                        player.PlaySync(); // 鳴り終わるまで待機してから終了
                    }
                }
                else
                {
                    SystemSounds.Asterisk.Play();
                    Thread.Sleep(500); // 音が途切れないよう少し待つ
                }
            }
            catch { }
        }

        // --- ⚙ 設定ダイアログ (参照ボタン・論理プロセッサ制限追加) ---
        private void BtnSettings_Click(object sender, EventArgs e)
        {
            using (Form sf = new Form())
            {
                sf.Text = "設定";
                sf.Size = new System.Drawing.Size(480, 360);
                sf.StartPosition = FormStartPosition.CenterParent;
                sf.FormBorderStyle = FormBorderStyle.FixedDialog;
                sf.MaximizeBox = false;

                // ffmpeg パス
                Label lblFfmpeg = new Label { Text = "ffmpeg.exe:", Top = 15, Left = 10, Width = 100 };
                TextBox txtFfmpeg = new TextBox { Text = config.FfmpegPath, Top = 12, Left = 110, Width = 260 };
                Button btnRefFfmpeg = new Button { Text = "参照...", Top = 10, Left = 380, Width = 70 };
                btnRefFfmpeg.Click += (s, ev) =>
                {
                    using (OpenFileDialog ofd = new OpenFileDialog { Filter = "実行ファイル (*.exe)|*.exe|すべてのファイル (*.*)|*.*" })
                    {
                        if (ofd.ShowDialog() == DialogResult.OK) txtFfmpeg.Text = ofd.FileName;
                    }
                };

                // 出力フォルダ
                Label lblOut = new Label { Text = "出力先フォルダ:", Top = 55, Left = 10, Width = 100 };
                TextBox txtOut = new TextBox { Text = config.OutputDir, Top = 52, Left = 110, Width = 260 };
                Button btnRefOut = new Button { Text = "参照...", Top = 50, Left = 380, Width = 70 };
                btnRefOut.Click += (s, ev) =>
                {
                    using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                    {
                        if (fbd.ShowDialog() == DialogResult.OK) txtOut.Text = fbd.SelectedPath;
                    }
                };

                // 完了時サウンド
                Label lblSound = new Label { Text = "完了音 (.wav):", Top = 95, Left = 10, Width = 100 };
                TextBox txtSound = new TextBox { Text = config.SoundPath, Top = 92, Left = 110, Width = 260 };
                Button btnRefSound = new Button { Text = "参照...", Top = 90, Left = 380, Width = 70 };
                btnRefSound.Click += (s, ev) =>
                {
                    using (OpenFileDialog ofd = new OpenFileDialog { Filter = "WAV Sound (*.wav)|*.wav" })
                    {
                        if (ofd.ShowDialog() == DialogResult.OK) txtSound.Text = ofd.FileName;
                    }
                };

                // 音量調整 & フォルダ自動オープン
                CheckBox chkLoud = new CheckBox { Text = "音量を自動均一化 (loudnorm)", Checked = config.EnableLoudnorm, Top = 135, Left = 10, Width = 220 };
                CheckBox chkOpenFolder = new CheckBox { Text = "完了時に出力先を開く", Checked = config.OpenFolderOnSuccess, Top = 135, Left = 240, Width = 200 };

                // 並列実行数（上限：CPU論理コア数）
                int maxCores = Environment.ProcessorCount;
                Label lblParallel = new Label { Text = $"並列数 (最大 {maxCores}):", Top = 175, Left = 10, Width = 120 };
                NumericUpDown numParallel = new NumericUpDown
                {
                    Value = Math.Min(config.MaxParallelism, maxCores),
                    Minimum = 1,
                    Maximum = maxCores,
                    Top = 172,
                    Left = 140,
                    Width = 60
                };

                Button btnSave = new Button { Text = "保存", Top = 250, Left = 180, Width = 100, DialogResult = DialogResult.OK };

                sf.Controls.AddRange(new Control[] {
                    lblFfmpeg, txtFfmpeg, btnRefFfmpeg,
                    lblOut, txtOut, btnRefOut,
                    lblSound, txtSound, btnRefSound,
                    chkLoud, chkOpenFolder,
                    lblParallel, numParallel,
                    btnSave
                });

                if (sf.ShowDialog() == DialogResult.OK)
                {
                    config.FfmpegPath = txtFfmpeg.Text;
                    config.OutputDir = txtOut.Text;
                    config.SoundPath = txtSound.Text;
                    config.EnableLoudnorm = chkLoud.Checked;
                    config.OpenFolderOnSuccess = chkOpenFolder.Checked;
                    config.MaxParallelism = (int)numParallel.Value;
                    SaveConfig();
                }
            }
        }

        private void CleanOldLogs()
        {
            try
            {
                string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log");
                if (Directory.Exists(logDir))
                {
                    var oldFiles = Directory.GetFiles(logDir, "*.log")
                        .Select(f => new FileInfo(f))
                        .Where(f => f.LastWriteTime < DateTime.Now.AddDays(-30));

                    foreach (var file in oldFiles)
                    {
                        file.Delete();
                    }
                }
            }
            catch { }
        }

        private void LoadConfig()
        {
            if (File.Exists(configPath))
            {
                string json = File.ReadAllText(configPath);
                config = JsonConvert.DeserializeObject<AppConfig>(json) ?? new AppConfig();
            }
        }

        private void SaveConfig()
        {
            string json = JsonConvert.SerializeObject(config, Formatting.Indented);
            File.WriteAllText(configPath, json);
        }
    }
}