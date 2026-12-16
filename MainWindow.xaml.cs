using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace ShutdownGuard;

public static class ShutdownGuardNative
{
    private const string DLL_NAME = "ShutdownGuardPlugin.dll";

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool InitializePlugin();

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ShutdownPlugin();

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    public static extern int CheckScheduledShutdowns(StringBuilder outBuffer, int bufferSize);

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    public static extern int CancelAllShutdowns(StringBuilder outLog, int logSize);

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsShutdownTimerActive();

    [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetShutdownTimerSeconds();
}

public class ShutdownTask
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string NextRun { get; set; } = "";
    public int SecondsRemaining { get; set; }
    public int Source { get; set; }
}

public class ShutdownCheckResult
{
    public int Count { get; set; }
    public ShutdownTask[] Tasks { get; set; } = Array.Empty<ShutdownTask>();
}

public class NewsItem
{
    public string Title { get; set; } = "";
    public string Date { get; set; } = "";
    public string Content { get; set; } = "";
    public bool IsNew { get; set; }
}

public class CancellationRecord
{
    public string Time { get; set; } = "";
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Type { get; set; } = "";
}

public partial class MainWindow : Window
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ShutdownGuard");

    private DispatcherTimer _monitorTimer = null!;
    private DispatcherTimer _countdownTimer = null!;
    private DispatcherTimer _fastPollTimer = null!;
    private DateTime? _nextShutdownTime;
    private bool _isMonitoringAllShutdowns = true;
    private bool _autoCancelEnabled = true;
    private WinForms.NotifyIcon _notifyIcon = null!;
    private bool _pluginLoaded = false;
    private bool _isAdmin = false;
    private ShutdownTask[] _detectedTasks = Array.Empty<ShutdownTask>();
    private ManagementEventWatcher? _shutdownProcessWatcher;
    private int _lastShutdownPid = -1;
    private List<CancellationRecord> _cancellationHistory = new();
    private readonly string _historyPath;
    private DateTime _lastAutoCancelTime = DateTime.MinValue;
    private readonly object _logLock = new();

    public MainWindow()
    {
        try { Directory.CreateDirectory(AppDataDir); } catch { }
        _historyPath = Path.Combine(AppDataDir, "cancellations.json");

        try
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
        }
        catch (Exception ex)
        {
            WinForms.MessageBox.Show($"Ошибка инициализации: {ex.Message}\n\n{ex.StackTrace}", "ShutdownGuard Error",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            throw;
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var sb = (Storyboard)FindResource("WindowOpen");
            sb.Begin(this);

            var pulse = (Storyboard)FindResource("PulseAnimation");
            pulse.Begin(StatusIndicator, true);

            LoadHistory();
            _isAdmin = IsUserAdmin();
            if (!_isAdmin)
            {
                AddLog("[WARN] Программа запущена БЕЗ прав администратора! Некоторые функции могут не работать.");
                ShowNotification("ShutdownGuard", "Запустите от имени администратора для полной защиты!", WinForms.ToolTipIcon.Warning);
            }
            else
            {
                AddLog("[OK] Права администратора подтверждены.");
            }

            try
            {
                _pluginLoaded = ShutdownGuardNative.InitializePlugin();
                if (_pluginLoaded)
                    AddLog("[PLUGIN] C++ плагин загружен успешно.");
                else
                    AddLog("[PLUGIN] Ошибка инициализации C++ плагина.");
            }
            catch (Exception ex)
            {
                AddLog($"[PLUGIN] Не удалось загрузить плагин: {ex.Message}");
            }

            SetupTrayIcon();
            SetupShutdownProcessWatcher();
            SetupFastPollTimer();
            LoadNews();
            AutoStartToggle.IsChecked = IsAutoStartEnabled();
            StartMonitoring();
            CheckScheduledShutdown();

            AddLog("ShutdownGuard v2.0 запущен. Автоматическая защита активна.");
            AddLog($"[INFO] Данные: {AppDataDir}");
            RefreshHistoryUI();
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка загрузки: {ex.Message}");
        }
    }

    private bool IsUserAdmin()
    {
        try
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
        catch { return false; }
    }

    private void SetupTrayIcon()
    {
        try
        {
            _notifyIcon = new WinForms.NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Shield,
                Text = "ShutdownGuard — защита активна. ПКМ для меню.",
                Visible = true
            };

            var contextMenu = new WinForms.ContextMenuStrip();
            contextMenu.Items.Add("Открыть", null, (s, e) => ShowWindow());
            contextMenu.Items.Add("Отменить отключение", null, (s, e) => CancelShutdownNow());
            contextMenu.Items.Add("Папка с данными", null, (s, e) =>
            {
                try { Process.Start("explorer.exe", AppDataDir); } catch { }
            });
            contextMenu.Items.Add(new WinForms.ToolStripSeparator());
            contextMenu.Items.Add("Выход", null, (s, e) =>
            {
                _notifyIcon.Dispose();
                System.Windows.Application.Current.Shutdown();
            });

            _notifyIcon.ContextMenuStrip = contextMenu;
            _notifyIcon.DoubleClick += (s, e) => ShowWindow();
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка трея: {ex.Message}");
        }
    }

    private void SetupShutdownProcessWatcher()
    {
        try
        {
            var query = new WqlEventQuery(
                "SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process' AND TargetInstance.Name = 'shutdown.exe'");
            _shutdownProcessWatcher = new ManagementEventWatcher(query);
            _shutdownProcessWatcher.EventArrived += (s, e) =>
            {
                if (!_isMonitoringAllShutdowns) return;

                try
                {
                    var target = e.NewEvent["TargetInstance"] as ManagementBaseObject;
                    if (target == null) return;

                    string? cmdLine = target["CommandLine"]?.ToString();
                    int pid = Convert.ToInt32(target["ProcessId"]);
                    if (pid == _lastShutdownPid) return;
                    _lastShutdownPid = pid;

                    if (string.IsNullOrEmpty(cmdLine)) return;

                    // Только /s и /r (shutdown/reboot). /a (abort), /l (logoff), /h (hibernate) НЕ трогаем.
                    bool isShutdownOrReboot =
                        System.Text.RegularExpressions.Regex.IsMatch(cmdLine, @"(^|\s)/(s|r)(\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (!isShutdownOrReboot)
                    {
                        Dispatcher.Invoke(() => AddLog($"[WATCHER] shutdown.exe (PID {pid}) — не shutdown/reboot, пропускаем: {cmdLine}"));
                        return;
                    }

                    var match = System.Text.RegularExpressions.Regex.Match(cmdLine, @"/(t|time)\s*(\d+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (match.Success && int.TryParse(match.Groups[2].Value, out int seconds))
                    {
                        Dispatcher.Invoke(() =>
                        {
                            AddLog($"[WATCHER] Обнаружен shutdown.exe (PID {pid}): /t {seconds}");
                            var task = new ShutdownTask
                            {
                                Name = "Active Shutdown Process (shutdown.exe)",
                                Path = "Process",
                                FullPath = "Process",
                                NextRun = DateTime.Now.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss"),
                                SecondsRemaining = seconds,
                                Source = 2
                            };
                            _detectedTasks = new[] { task };
                            _nextShutdownTime = DateTime.Now.AddSeconds(seconds);
                            UpdateUIWithShutdown(_nextShutdownTime.Value, task);
                            ShowNotification("ShutdownGuard", $"Обнаружено отключение через {seconds} сек!", WinForms.ToolTipIcon.Warning);
                            TryAutoCancel("WMI-наблюдатель");
                        });
                    }
                    else
                    {
                        Dispatcher.Invoke(() => AddLog($"[WATCHER] shutdown.exe без /t: {cmdLine}"));
                    }
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => AddLog($"[WATCHER] Ошибка: {ex.Message}"));
                }
            };
            _shutdownProcessWatcher.Start();
            AddLog("[WATCHER] WMI-наблюдатель за shutdown.exe запущен.");
        }
        catch (Exception ex)
        {
            AddLog($"[WATCHER] Не удалось запустить наблюдатель: {ex.Message}");
        }
    }

    private void SetupFastPollTimer()
    {
        _fastPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _fastPollTimer.Tick += (s, e) =>
        {
            if (!_isMonitoringAllShutdowns) return;

            try
            {
                var procs = Process.GetProcessesByName("shutdown");
                foreach (var proc in procs)
                {
                    try
                    {
                        if (proc.Id == _lastShutdownPid) { proc.Dispose(); continue; }
                        _lastShutdownPid = proc.Id;

                        using (var searcher = new ManagementObjectSearcher(
                            $"SELECT CommandLine FROM Win32_Process WHERE ProcessId={proc.Id}"))
                        {
                            foreach (ManagementObject obj in searcher.Get())
                            {
                                string? cmdLine = obj["CommandLine"]?.ToString();
                                if (string.IsNullOrEmpty(cmdLine)) continue;

                                bool isShutdownOrReboot =
                                    System.Text.RegularExpressions.Regex.IsMatch(cmdLine, @"(^|\s)/(s|r)(\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (!isShutdownOrReboot) continue;

                                var match = System.Text.RegularExpressions.Regex.Match(cmdLine, @"/(t|time)\s*(\d+)",
                                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (!match.Success || !int.TryParse(match.Groups[2].Value, out int seconds)) continue;

                                Dispatcher.Invoke(() =>
                                {
                                    AddLog($"[FASTPOLL] Обнаружен shutdown.exe (PID {proc.Id}): {seconds}с");
                                    var task = new ShutdownTask
                                    {
                                        Name = "Active Shutdown Process (shutdown.exe)",
                                        Path = "Process",
                                        FullPath = "Process",
                                        NextRun = DateTime.Now.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss"),
                                        SecondsRemaining = seconds,
                                        Source = 2
                                    };
                                    _detectedTasks = new[] { task };
                                    _nextShutdownTime = DateTime.Now.AddSeconds(seconds);
                                    UpdateUIWithShutdown(_nextShutdownTime.Value, task);
                                    TryAutoCancel("Fast-poll");
                                });
                            }
                        }
                    }
                    catch { }
                    finally { try { proc.Dispose(); } catch { } }
                }
            }
            catch { }
        };
        _fastPollTimer.Start();
        AddLog("[FASTPOLL] Быстрый опрос процессов (500мс) запущен.");
    }

    private void LoadHistory()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                string json = File.ReadAllText(_historyPath);
                var history = JsonSerializer.Deserialize<List<CancellationRecord>>(json);
                if (history != null) _cancellationHistory = history;
            }
        }
        catch (Exception ex)
        {
            AddLog($"[HISTORY] Ошибка загрузки истории: {ex.Message}");
        }
    }

    private void SaveHistory()
    {
        try
        {
            string json = JsonSerializer.Serialize(_cancellationHistory, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_historyPath, json);
        }
        catch (Exception ex)
        {
            AddLog($"[HISTORY] Ошибка сохранения: {ex.Message}");
        }
    }

    private void AddToHistory(string name, string source, string type)
    {
        var record = new CancellationRecord
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Name = name,
            Source = source,
            Type = type
        };
        _cancellationHistory.Insert(0, record);
        if (_cancellationHistory.Count > 100)
            _cancellationHistory = _cancellationHistory.Take(100).ToList();
        SaveHistory();
        RefreshHistoryUI();
    }

    private void RefreshHistoryUI()
    {
        Dispatcher.Invoke(() =>
        {
            HistoryPanel.Children.Clear();
            CancelCountText.Text = $"{_cancellationHistory.Count} отмен";

            if (_cancellationHistory.Count == 0)
            {
                HistoryPanel.Children.Add(new TextBlock
                {
                    Text = "История пуста",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(0, 60, 0, 0)
                });
                return;
            }

            foreach (var record in _cancellationHistory)
            {
                var border = new Border
                {
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(30, 99, 102, 241)),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 99, 102, 241))
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var timeText = new TextBlock
                {
                    Text = record.Time,
                    FontSize = 11,
                    Foreground = (SolidColorBrush)FindResource("AccentGlowBrush"),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                Grid.SetColumn(timeText, 0);
                grid.Children.Add(timeText);

                var infoStack = new StackPanel();
                infoStack.Children.Add(new TextBlock
                {
                    Text = record.Name,
                    FontSize = 12,
                    Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush"),
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                infoStack.Children.Add(new TextBlock
                {
                    Text = $"{record.Source} · {record.Type}",
                    FontSize = 10,
                    Foreground = (SolidColorBrush)FindResource("TextSecondaryBrush"),
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(infoStack, 1);
                grid.Children.Add(infoStack);

                border.Child = grid;
                HistoryPanel.Children.Add(border);
            }

            HistoryScrollViewer.ScrollToTop();
        });
    }

    private void LoadNews()
    {
        try
        {
            // Ищем news.json сначала в LocalAppData (переопределение), потом рядом с exe
            string newsLocal = Path.Combine(AppDataDir, "news.json");
            string newsExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "news.json");
            string newsPath = File.Exists(newsLocal) ? newsLocal : newsExe;

            if (File.Exists(newsPath))
            {
                // Ограничение размера — защита от гигантских файлов
                var fi = new FileInfo(newsPath);
                if (fi.Length > 256 * 1024)
                {
                    AddLog("[NEWS] news.json слишком большой (>256KB), пропускаем.");
                    LoadDefaultNews();
                    return;
                }

                string json = File.ReadAllText(newsPath);
                var news = JsonSerializer.Deserialize<NewsItem[]>(json);
                if (news != null && news.Length > 0)
                {
                    Dispatcher.Invoke(() =>
                    {
                        NewsPanel.Children.Clear();
                        foreach (var item in news)
                        {
                            var border = new Border
                            {
                                Background = (SolidColorBrush)FindResource("BgCardBrush"),
                                BorderBrush = (SolidColorBrush)FindResource("BorderBrush"),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(10),
                                Padding = new Thickness(16),
                                Margin = new Thickness(0, 0, 0, 8)
                            };

                            var stack = new StackPanel();
                            var titleRow = new Grid();
                            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                            if (item.IsNew)
                            {
                                var newBadge = new Border
                                {
                                    Background = (SolidColorBrush)FindResource("AccentBrush"),
                                    CornerRadius = new CornerRadius(4),
                                    Padding = new Thickness(6, 2, 6, 2),
                                    Margin = new Thickness(0, 0, 8, 0),
                                    VerticalAlignment = VerticalAlignment.Center
                                };
                                newBadge.Child = new TextBlock
                                {
                                    Text = "NEW",
                                    FontSize = 10,
                                    FontWeight = FontWeights.Bold,
                                    Foreground = System.Windows.Media.Brushes.White
                                };
                                Grid.SetColumn(newBadge, 0);
                                titleRow.Children.Add(newBadge);
                            }

                            var titleText = new TextBlock
                            {
                                Text = item.Title,
                                FontSize = 14,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush"),
                                VerticalAlignment = VerticalAlignment.Center
                            };
                            Grid.SetColumn(titleText, item.IsNew ? 1 : 0);
                            titleRow.Children.Add(titleText);

                            stack.Children.Add(titleRow);
                            stack.Children.Add(new TextBlock
                            {
                                Text = item.Date,
                                FontSize = 11,
                                Foreground = (SolidColorBrush)FindResource("TextSecondaryBrush"),
                                Margin = new Thickness(0, 4, 0, 0)
                            });
                            stack.Children.Add(new TextBlock
                            {
                                Text = item.Content,
                                FontSize = 12,
                                Foreground = (SolidColorBrush)FindResource("TextSecondaryBrush"),
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 6, 0, 0)
                            });

                            border.Child = stack;
                            NewsPanel.Children.Add(border);
                        }
                    });
                    AddLog($"[NEWS] Загружено {news.Length} новостей из {newsPath}");
                    return;
                }
            }

            LoadDefaultNews();
        }
        catch (Exception ex)
        {
            AddLog($"[NEWS] Ошибка загрузки: {ex.Message}");
            LoadDefaultNews();
        }
    }

    private void LoadDefaultNews()
    {
        Dispatcher.Invoke(() =>
        {
            NewsPanel.Children.Clear();
            var border = new Border
            {
                Background = (SolidColorBrush)FindResource("BgCardBrush"),
                BorderBrush = (SolidColorBrush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = "ShutdownGuard v2.0",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush")
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Создайте news.json в папке программы или в %LOCALAPPDATA%\\ShutdownGuard\\, " +
                       "чтобы отображать здесь свои новости.",
                FontSize = 12,
                Foreground = (SolidColorBrush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
            border.Child = stack;
            NewsPanel.Children.Add(border);
        });
    }

    private void ShowWindow()
    {
        try
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            var sb = (Storyboard)FindResource("WindowOpen");
            sb.Begin(this);
        }
        catch { }
    }

    private void StartMonitoring()
    {
        _monitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _monitorTimer.Tick += (s, e) => CheckScheduledShutdown();
        _monitorTimer.Start();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (s, e) => UpdateCountdown();
        _countdownTimer.Start();
    }

    private int GetShutdownTimerFromWMI()
    {
        try
        {
            using (var searcher = new ManagementObjectSearcher(
                "SELECT CommandLine FROM Win32_Process WHERE Name='shutdown.exe'"))
            {
                foreach (ManagementObject obj in searcher.Get())
                {
                    string? cmdLine = obj["CommandLine"]?.ToString();
                    if (string.IsNullOrEmpty(cmdLine)) continue;

                    // только /s или /r
                    bool isShutdownOrReboot =
                        System.Text.RegularExpressions.Regex.IsMatch(cmdLine, @"(^|\s)/(s|r)(\s|$)",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!isShutdownOrReboot) continue;

                    var match = System.Text.RegularExpressions.Regex.Match(cmdLine, @"/(t|time)\s*(\d+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success && int.TryParse(match.Groups[2].Value, out int seconds))
                        return seconds;
                }
            }
        }
        catch (Exception ex)
        {
            AddLog($"[WMI] Ошибка чтения процесса: {ex.Message}");
        }
        return -1;
    }

    private void CheckScheduledShutdown()
    {
        if (!_isMonitoringAllShutdowns) return;

        try
        {
            int wmiSeconds = GetShutdownTimerFromWMI();
            bool wmiFound = wmiSeconds >= 0;

            if (!_pluginLoaded)
            {
                if (wmiFound)
                {
                    _nextShutdownTime = DateTime.Now.AddSeconds(wmiSeconds);
                    var task = new ShutdownTask
                    {
                        Name = "Active Shutdown Process (shutdown.exe)",
                        Path = "Process",
                        FullPath = "Process",
                        NextRun = _nextShutdownTime.Value.ToString("yyyy-MM-dd HH:mm:ss"),
                        SecondsRemaining = wmiSeconds,
                        Source = 2
                    };
                    _detectedTasks = new[] { task };
                    UpdateUIWithShutdown(_nextShutdownTime.Value, task);
                    TryAutoCancel("WMI fallback");
                    return;
                }
                ResetUINoShutdown();
                return;
            }

            var sb = new StringBuilder(32768);
            int count = ShutdownGuardNative.CheckScheduledShutdowns(sb, sb.Capacity);
            string json = sb.ToString();

            if (count > 0 && !string.IsNullOrEmpty(json))
            {
                try
                {
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var result = JsonSerializer.Deserialize<ShutdownCheckResult>(json, options);

                    if (result != null && result.Tasks != null && result.Tasks.Length > 0)
                    {
                        // Если плагин НЕ нашёл shutdown.exe, но WMI нашёл — добавляем WMI-задачу.
                        // Если плагин УЖЕ нашёл (Source==2) — НЕ трогаем его secondsRemaining
                        // (плагин через NtQuerySystemInformation(0x25) даёт точное оставшееся время,
                        //  а WMI отдаёт ИСХОДНОЕ значение /t, что ломает обратный отсчёт).
                        if (wmiFound && !result.Tasks.Any(t => t.Source == 2))
                        {
                            var wmiTask = new ShutdownTask
                            {
                                Name = "Active Shutdown Process (shutdown.exe)",
                                Path = "Process",
                                FullPath = "Process",
                                NextRun = DateTime.Now.AddSeconds(wmiSeconds).ToString("yyyy-MM-dd HH:mm:ss"),
                                SecondsRemaining = wmiSeconds,
                                Source = 2
                            };
                            var list = result.Tasks.ToList();
                            list.Insert(0, wmiTask);
                            result.Tasks = list.ToArray();
                            result.Count = list.Count;
                        }

                        _detectedTasks = result.Tasks;

                        ShutdownTask? nearest = null;
                        int minSeconds = int.MaxValue;

                        foreach (var task in result.Tasks)
                        {
                            if (task.SecondsRemaining > 0 && task.SecondsRemaining < minSeconds)
                            {
                                minSeconds = task.SecondsRemaining;
                                nearest = task;
                            }
                        }

                        if (nearest == null)
                        {
                            foreach (var task in result.Tasks)
                            {
                                if (DateTime.TryParse(task.NextRun, out var parsedTime) && parsedTime > DateTime.Now)
                                {
                                    nearest = task;
                                    break;
                                }
                            }
                        }

                        if (nearest != null)
                        {
                            if (nearest.SecondsRemaining > 0)
                            {
                                _nextShutdownTime = DateTime.Now.AddSeconds(nearest.SecondsRemaining);
                                UpdateUIWithShutdown(_nextShutdownTime.Value, nearest);
                            }
                            else if (DateTime.TryParse(nearest.NextRun, out var parsedTime))
                            {
                                _nextShutdownTime = parsedTime;
                                UpdateUIWithShutdown(parsedTime, nearest);
                            }
                            else
                            {
                                UpdateUIWithUnknownShutdown(nearest);
                            }

                            TryAutoCancel("планировщик задач");
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    AddLog($"[PLUGIN] Ошибка парсинга JSON: {ex.Message}");
                }
            }

            ResetUINoShutdown();
        }
        catch (Exception ex)
        {
            AddLog($"[PLUGIN] Ошибка проверки: {ex.Message}");
        }
    }

    private void TryAutoCancel(string reason)
    {
        if (!_autoCancelEnabled || !_isMonitoringAllShutdowns) return;

        // Не даём авто-отмене сработать 10 раз подряд с разных источников
        if ((DateTime.Now - _lastAutoCancelTime).TotalSeconds < 5) return;
        _lastAutoCancelTime = DateTime.Now;

        AddLog($"[AUTO] {reason} — авто-отмена...");
        CancelShutdownNow();
    }

    private void ResetUINoShutdown()
    {
        _detectedTasks = Array.Empty<ShutdownTask>();
        _nextShutdownTime = null;
        Dispatcher.Invoke(() =>
        {
            CountdownText.Text = "Нет запланированных отключений";
            NextShutdownText.Text = "Не обнаружено";
            NextShutdownText.Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush");
            StatusBrush.Color = (System.Windows.Media.Color)FindResource("SuccessColor");
            StatusTitle.Text = "Защита активна";
            StatusSubtitle.Text = "Мониторинг запланированного отключения...";
        });
    }

    private void UpdateUIWithShutdown(DateTime shutdownTime, ShutdownTask task)
    {
        Dispatcher.Invoke(() =>
        {
            string sourceName = task.Source switch
            {
                1 => "планировщик",
                2 => "shutdown /t",
                3 => "WMIC",
                _ => "неизвестно"
            };

            NextShutdownText.Text = shutdownTime.ToString("HH:mm:ss");
            NextShutdownText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            StatusBrush.Color = (System.Windows.Media.Color)FindResource("WarningColor");
            StatusTitle.Text = "Обнаружено отключение";
            StatusSubtitle.Text = $"{task.Name} | {sourceName} | {shutdownTime:HH:mm:ss}";
        });
    }

    private void UpdateUIWithUnknownShutdown(ShutdownTask task)
    {
        Dispatcher.Invoke(() =>
        {
            string sourceName = task.Source switch
            {
                1 => "планировщик",
                2 => "shutdown /t",
                3 => "WMIC",
                _ => "неизвестно"
            };

            NextShutdownText.Text = "Обнаружено";
            NextShutdownText.Foreground = (SolidColorBrush)FindResource("WarningBrush");
            StatusBrush.Color = (System.Windows.Media.Color)FindResource("WarningColor");
            StatusTitle.Text = "Обнаружено отключение";
            StatusSubtitle.Text = $"{task.Name} | {sourceName}";
        });
    }

    private void UpdateCountdown()
    {
        Dispatcher.Invoke(() =>
        {
            if (_nextShutdownTime.HasValue)
            {
                var remaining = _nextShutdownTime.Value - DateTime.Now;
                if (remaining.TotalSeconds > 0)
                {
                    CountdownText.Text = $"Осталось: {remaining:hh\\:mm\\:ss}";
                }
                else
                {
                    CountdownText.Text = "Время истекло";
                    _nextShutdownTime = null;
                }
            }
            else
            {
                CountdownText.Text = "Нет запланированных отключений";
            }

            if (ClockHand.RenderTransform is RotateTransform rt)
                rt.Angle = (DateTime.Now.Second / 60.0) * 360;
        });
    }

    private void CancelShutdownNow()
    {
        if (!_pluginLoaded)
        {
            AddLog("[PLUGIN] Плагин не загружен, пробуем shutdown /a напрямую...");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c shutdown /a",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var proc = Process.Start(psi))
                {
                    proc?.WaitForExit(5000);
                    if (proc?.ExitCode == 0)
                    {
                        AddLog("[OK] shutdown /a: Таймер отменен (fallback)");
                        ShowNotification("ShutdownGuard", "Отключение отменено!", WinForms.ToolTipIcon.Info);
                        AddToHistory("shutdown.exe (fallback)", "shutdown /a", "Прямая отмена");
                        _nextShutdownTime = null;
                        _detectedTasks = Array.Empty<ShutdownTask>();
                        ResetUINoShutdown();
                        return;
                    }
                }
            }
            catch { }
            AddLog("[FAIL] Не удалось отменить отключение без плагина.");
            return;
        }

        if (!_isAdmin)
        {
            AddLog("[WARN] Нет прав администратора! Отмена может не сработать.");
        }

        try
        {
            var sb = new StringBuilder(8192);
            int cancelled = ShutdownGuardNative.CancelAllShutdowns(sb, sb.Capacity);
            string log = sb.ToString();

            var lines = log.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    AddLog($"[CANCEL] {line.Trim()}");
            }

            if (cancelled > 0)
            {
                ShowNotification("ShutdownGuard", $"Отменено {cancelled} запланированных отключений!", WinForms.ToolTipIcon.Info);

                string cancelledName = _detectedTasks.Length > 0 ? _detectedTasks[0].Name : "Неизвестная задача";
                string cancelledSource = _detectedTasks.Length > 0
                    ? (_detectedTasks[0].Source switch { 1 => "Планировщик", 2 => "shutdown /t", 3 => "WMIC", _ => "Неизвестно" })
                    : "Неизвестно";
                AddToHistory(cancelledName, cancelledSource, "Авто-отмена");

                _nextShutdownTime = null;
                _detectedTasks = Array.Empty<ShutdownTask>();

                Dispatcher.Invoke(() =>
                {
                    StatusBrush.Color = (System.Windows.Media.Color)FindResource("SuccessColor");
                    StatusTitle.Text = "Отключение отменено";
                    StatusSubtitle.Text = $"Отменено в {DateTime.Now:HH:mm:ss}";
                    CountdownText.Text = "Нет запланированных отключений";
                    NextShutdownText.Text = "Не обнаружено";
                    NextShutdownText.Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush");
                });

                var checkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                checkTimer.Tick += (s, e) =>
                {
                    checkTimer.Stop();
                    CheckScheduledShutdown();
                };
                checkTimer.Start();
            }
            else
            {
                AddLog("[CANCEL] Ничего не найдено для отмены.");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[CANCEL] Ошибка: {ex.Message}");
        }
    }

    private void ShowNotification(string title, string message, WinForms.ToolTipIcon icon)
    {
        try { _notifyIcon?.ShowBalloonTip(5000, title, message, icon); }
        catch { }
    }

    private void AddLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";

        try
        {
            Dispatcher.Invoke(() =>
            {
                LogTextBlock.Text += line + "\n";
                LogScrollViewer.ScrollToEnd();
            });
        }
        catch { }

        // Файловый лог с суточной ротацией
        try
        {
            string logPath = Path.Combine(AppDataDir, $"log_{DateTime.Now:yyyyMMdd}.txt");
            lock (_logLock)
            {
                File.AppendAllText(logPath, line + Environment.NewLine);
            }
        }
        catch { }
    }

    private void CopyLogToClipboard()
    {
        try
        {
            string logText = "";
            Dispatcher.Invoke(() => logText = LogTextBlock.Text);

            if (!string.IsNullOrEmpty(logText))
            {
                System.Windows.Clipboard.SetText(logText);
                AddLog("Логи скопированы в буфер обмена.");
                ShowNotification("ShutdownGuard", "Логи скопированы в буфер обмена!", WinForms.ToolTipIcon.Info);
            }
            else
            {
                AddLog("Лог пуст, нечего копировать.");
            }
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка копирования: {ex.Message}");
        }
    }

    private bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false);
            return key?.GetValue("ShutdownGuard") != null;
        }
        catch { return false; }
    }

    private void EnableAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            var exePath = Process.GetCurrentProcess().MainModule?.FileName ??
                         System.Reflection.Assembly.GetExecutingAssembly().Location;
            key?.SetValue("ShutdownGuard", $"\"{exePath}\"");
            AddLog("Автозапуск включён");
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка автозапуска: {ex.Message}");
        }
    }

    private void DisableAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            key?.DeleteValue("ShutdownGuard", false);
            AddLog("Автозапуск отключён");
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка: {ex.Message}");
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else
            DragMove();
    }

    // Кнопка "−" — свернуть в таскбар
    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    // Кнопка "×" — скрыть в трей (программа продолжает работать)
    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        try
        {
            _notifyIcon?.ShowBalloonTip(3000, "ShutdownGuard",
                "Свёрнуто в трей. Защита продолжает работать. ПКМ по иконке — меню.",
                WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _monitorTimer?.Stop();
        _countdownTimer?.Stop();
        _fastPollTimer?.Stop();
        try { _shutdownProcessWatcher?.Stop(); _shutdownProcessWatcher?.Dispose(); }
        catch { }
        try { _notifyIcon?.Dispose(); }
        catch { }
        try { ShutdownGuardNative.ShutdownPlugin(); }
        catch { }
    }

    private void AutoStartToggle_Checked(object sender, RoutedEventArgs e) => EnableAutoStart();
    private void AutoStartToggle_Unchecked(object sender, RoutedEventArgs e) => DisableAutoStart();

    private void AllShutdownsToggle_Checked(object sender, RoutedEventArgs e)
    {
        _isMonitoringAllShutdowns = true;
        AddLog("Мониторинг отключений включён.");
        CheckScheduledShutdown();
    }

    private void AllShutdownsToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        _isMonitoringAllShutdowns = false;
        AddLog("Мониторинг отключений отключён.");
        ResetUINoShutdown();
    }

    private void AutoCancelToggle_Checked(object sender, RoutedEventArgs e)
    {
        _autoCancelEnabled = true;
        AddLog("Авто-отмена отключения включена.");

        // Авто-отмена без мониторинга не имеет смысла — предупреждаем
        if (!_isMonitoringAllShutdowns)
            AddLog("[WARN] Мониторинг выключен — авто-отмена не сработает.");
    }

    private void AutoCancelToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        _autoCancelEnabled = false;
        AddLog("Авто-отмена отключения отключена.");
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _cancellationHistory.Clear();
        SaveHistory();
        RefreshHistoryUI();
        AddLog("[HISTORY] История отмен очищена.");
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e) => LogTextBlock.Text = "";
    private void CopyLogButton_Click(object sender, RoutedEventArgs e) => CopyLogToClipboard();
}