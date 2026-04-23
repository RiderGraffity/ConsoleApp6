using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Text.RegularExpressions;
using Application = System.Windows.Forms.Application;
using Label = System.Windows.Forms.Label;

namespace ForbiddenWordsApp
{
    class Program
    {
        private static Mutex _mutex = new Mutex(true, "{UNIQUE-ID-FOR-FORBIDDEN-SEARCH-APP}");

        [STAThread]
        static void Main(string[] args)
        {
            if (!_mutex.WaitOne(TimeSpan.Zero, true))
            {
                MessageBox.Show("Програма вже запущена!");
                return;
            }


            if (args.Contains("--no-gui"))
            {
                ConsoleHelper.RunConsole(args);
            }
            else
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }

    public class SearchLogic
    {
        private CancellationTokenSource? _cts;
        private readonly ManualResetEventSlim _pauseEvent = new ManualResetEventSlim(true);
        private Dictionary<string, int> _stats = new Dictionary<string, int>();
        private List<string> _foundFilesInfo = new List<string>();

        public event Action<string>? OnFileFound;
        public event Action<string>? OnStatusUpdate;
        public event Action? OnFinished;

        public void Pause() => _pauseEvent.Reset();
        public void Resume() => _pauseEvent.Set();
        public void Stop() { _cts?.Cancel(); _pauseEvent.Set(); }

        public async Task Start(List<string> forbiddenWords, string outputDir)
        {
            _cts = new CancellationTokenSource();
            _stats.Clear();
            _foundFilesInfo.Clear();
            Directory.CreateDirectory(outputDir);

            try
            {
                await Task.Run(() =>
                {
                    var drives = DriveInfo.GetDrives().Where(d => d.IsReady);
                    foreach (var drive in drives)
                    {
                        ScanFolder(drive.RootDirectory, forbiddenWords, outputDir, _cts.Token);
                    }
                }, _cts.Token);

                SaveReport(outputDir);
            }
            catch (OperationCanceledException) { OnStatusUpdate?.Invoke("Роботу зупинено."); }
            finally { OnFinished?.Invoke(); }
        }

        private void ScanFolder(DirectoryInfo dir, List<string> words, string outputDir, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _pauseEvent.Wait(token);

            try
            {
                foreach (var file in dir.GetFiles())
                {
                    token.ThrowIfCancellationRequested();
                    _pauseEvent.Wait(token);
                    ProcessFile(file, words, outputDir);
                }

                foreach (var subDir in dir.GetDirectories())
                {
                    ScanFolder(subDir, words, outputDir, token);
                }
            }
            catch { }
        }

        private void ProcessFile(FileInfo file, List<string> words, string outputDir)
        {
            try
            {
                if (file.Length > 20 * 1024 * 1024) return; 

                string content = File.ReadAllText(file.FullName);
                bool isDirty = false;
                int totalFileReplacements = 0;

                foreach (var word in words)
                {
                    int matches = Regex.Matches(content, Regex.Escape(word), RegexOptions.IgnoreCase).Count;
                    if (matches > 0)
                    {
                        content = Regex.Replace(content, Regex.Escape(word), "*******", RegexOptions.IgnoreCase);
                        isDirty = true;
                        totalFileReplacements += matches;

                        lock (_stats)
                        {
                            if (_stats.ContainsKey(word)) _stats[word] += matches;
                            else _stats[word] = matches;
                        }
                    }
                }

                if (isDirty)
                {

                    string origPath = Path.Combine(outputDir, "ORIG_" + file.Name);
                    File.Copy(file.FullName, origPath, true);


                    string censoredPath = Path.Combine(outputDir, "CENSORED_" + file.Name);
                    File.WriteAllText(censoredPath, content);


                    lock (_foundFilesInfo)
                    {
                        _foundFilesInfo.Add($"Файл: {file.FullName} | Розмір: {file.Length} байт | Замін: {totalFileReplacements}");
                    }
                    OnFileFound?.Invoke(file.Name);
                }
            }
            catch { }
        }

        private void SaveReport(string outputDir)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== ЗВІТ ПРО ПОШУК ЗАБОРОНЕНИХ СЛІВ ===");
            sb.AppendLine($"Дата: {DateTime.Now}");

            sb.AppendLine("\n--- ТОП-10 ЗАБОРОНЕНИХ СЛІВ ---");
            var top10 = _stats.OrderByDescending(x => x.Value).Take(10);
            foreach (var item in top10) sb.AppendLine($"{item.Key}: {item.Value} разів");

            sb.AppendLine("\n--- ДЕТАЛІ ПО ФАЙЛАХ ---");
            foreach (var line in _foundFilesInfo) sb.AppendLine(line);

            File.WriteAllText(Path.Combine(outputDir, "Final_Report.txt"), sb.ToString());
        }
    }

    public class MainForm : Form
    {
        private SearchLogic _logic = new SearchLogic();
        private TextBox _txtWords = new TextBox { Multiline = true, Dock = DockStyle.Top, Height = 60 };
        private ListBox _lstFiles = new ListBox { Dock = DockStyle.Fill };
        private Button _btnStart = new Button { Text = "Старт", Left = 10, Top = 105, Width = 70 };
        private Button _btnPause = new Button { Text = "Пауза", Left = 85, Top = 105, Width = 80, Enabled = false };
        private Button _btnStop = new Button { Text = "Стоп", Left = 170, Top = 105, Width = 70, Enabled = false };
        private Button _btnLoadFile = new Button { Text = "З файлу...", Left = 245, Top = 105, Width = 80 };
        private ProgressBar _pb = new ProgressBar { Dock = DockStyle.Bottom, Style = ProgressBarStyle.Marquee, Visible = false };

        public MainForm()
        {
            this.Text = "Forbidden Search (v1.0)";
            this.Size = new System.Drawing.Size(500, 450);
            this.StartPosition = FormStartPosition.CenterScreen;

            Panel pnl = new Panel { Dock = DockStyle.Top, Height = 140 };
            pnl.Controls.AddRange(new Control[] { _btnStart, _btnPause, _btnStop, _btnLoadFile, _txtWords, new Label { Text = "Слова через кому:", Top = 5, Left = 10 } });
            _txtWords.Top = 25; _txtWords.Width = 460; _txtWords.Left = 10;

            this.Controls.Add(_lstFiles);
            this.Controls.Add(pnl);
            this.Controls.Add(_pb);

            _btnStart.Click += async (s, e) => {
                var words = _txtWords.Text.Split(',').Select(w => w.Trim()).Where(w => w != "").ToList();
                if (words.Count == 0) return;

                SetState(true);
                _lstFiles.Items.Clear();
                await _logic.Start(words, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Results"));
            };

            _btnPause.Click += (s, e) => {
                if (_btnPause.Text == "Пауза") { _logic.Pause(); _btnPause.Text = "Продовжити"; }
                else { _logic.Resume(); _btnPause.Text = "Пауза"; }
            };

            _btnStop.Click += (s, e) => _logic.Stop();

            _btnLoadFile.Click += (s, e) => {
                OpenFileDialog ofd = new OpenFileDialog();
                if (ofd.ShowDialog() == DialogResult.OK) _txtWords.Text = File.ReadAllText(ofd.FileName);
            };

            _logic.OnFileFound += (name) => this.Invoke(new Action(() => _lstFiles.Items.Add(name)));
            _logic.OnFinished += () => this.Invoke(new Action(() => { SetState(false); MessageBox.Show("Завершено!"); }));
        }

        private void SetState(bool running)
        {
            _btnStart.Enabled = !running;
            _btnStop.Enabled = running;
            _btnPause.Enabled = running;
            _pb.Visible = running;
            _btnPause.Text = "Пауза";
        }
    }

    public static class ConsoleHelper
    {
        public static void RunConsole(string[] args)
        {
            var logic = new SearchLogic();
            var words = new List<string> { "заборонене", "слово" };

            logic.OnFileFound += (name) => Console.WriteLine($"Знайдено: {name}");
            logic.Start(words, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ConsoleResults")).Wait();

            Console.WriteLine("Готово. Результати у папці ConsoleResults.");
        }
    }
}