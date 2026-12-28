using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using GameSentinel.Analysis.Detection;
using GameSentinel.Analysis.Diagnostics;
using GameSentinel.Analysis.Reporting;
using GameSentinel.App.Services;
using GameSentinel.App.ViewModels;
using GameSentinel.Core.Models;
using GameSentinel.Core.Session;

namespace GameSentinel.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly MonitoringSessionCoordinator _coordinator = new();
    private readonly IncidentDetector _detector = new();
    private readonly GlobalHotkeyService _hotkey = new();
    private readonly TrayIconService _tray = new();
    private readonly System.Windows.Threading.DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private DateTime _lastUiUpdate = DateTime.MinValue;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        _coordinator.SampleCollected += OnSampleCollected;
        _coordinator.EventCaptured += OnEventCaptured;
        _coordinator.DisplayTopologyChanged += OnDisplayTopologyChanged;
        _previewTimer.Tick += OnPreviewTimerTick;

        _hotkey.HotkeyPressed += (_, _) => Dispatcher.Invoke(() => MarkFreeze("Atalho global Ctrl+Shift+M"));
        _tray.RestoreRequested += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        _tray.MarkRequested += (_, _) => Dispatcher.Invoke(() => MarkFreeze("Menu da bandeja"));
        _tray.StopReportRequested += async (_, _) => await Dispatcher.InvokeAsync(StopAndReportAsync);
        _tray.ExitRequested += (_, _) => Dispatcher.Invoke(() => { _exiting = true; Close(); });

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hotkey.Register(this);
        try
        {
            var inv = _coordinator.CaptureCurrentInventory();
            _vm.ApplyInventory(inv);
            var preview = _coordinator.CollectSinglePreviewSample();
            _vm.ApplySample(preview);
            _vm.StatusText = _hotkey.IsRegistered
                ? "Pronto. Atalho global Ctrl+Shift+M ativo."
                : "Pronto. (Atalho Ctrl+Shift+M já está em uso por outro app.)";
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Inicializado com aviso: {ex.Message}";
        }

        _previewTimer.Start();
    }

    private void OnPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_coordinator.IsRunning) return;
        try
        {
            var preview = _coordinator.CollectSinglePreviewSample();
            _vm.ApplySample(preview);
        }
        catch { }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting && _coordinator.IsRunning)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloon("GameSentinel continua rodando", "O monitoramento segue na bandeja. Pressione Ctrl+Shift+M se travar.");
            return;
        }

        _previewTimer.Stop();
        _hotkey.Dispose();
        _tray.Dispose();
        _coordinator.Dispose();
    }

    private void OnSampleCollected(object? sender, TelemetrySample sample)
    {
        var newIncidents = _detector.ProcessSample(
            sample,
            _coordinator.GetRingBufferSnapshot(),
            () => _coordinator.CaptureTopProcesses(6));

        var now = DateTime.UtcNow;
        if ((now - _lastUiUpdate).TotalMilliseconds < 450 && newIncidents.Count == 0)
            return;
        _lastUiUpdate = now;

        Dispatcher.BeginInvoke(() =>
        {
            _vm.ApplySample(sample);
            foreach (var inc in newIncidents)
                _vm.AddIncident(inc);
        });
    }

    private void OnEventCaptured(object? sender, SystemEventRecord ev)
    {
        var inc = _detector.ProcessEvent(
            ev,
            _coordinator.GetRingBufferSnapshot(),
            () => _coordinator.CaptureTopProcesses(6));

        if (inc != null)
        {
            Dispatcher.BeginInvoke(() => _vm.AddIncident(inc));
        }
    }

    private void OnDisplayTopologyChanged(object? sender, DisplayTopologyChangeEvent change)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _vm.MonitorLines.Clear();
            _vm.MonitorsHeader = $"Monitores Ativos ({change.CurrentCount})";
            foreach (var m in change.CurrentMonitors)
            {
                _vm.MonitorLines.Add($"• {m.FriendlyName} — {m.Width}×{m.Height} @{m.RefreshRateHz:F0} Hz ({m.OutputTechnology})");
            }
        });
    }

    private async void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        if (!_coordinator.IsRunning)
        {
            try
            {
                _detector.Reset();
                _vm.Incidents.Clear();
                _coordinator.Start();
                _vm.IsMonitoring = true;
                _tray.UpdateMonitoringState(true);
                _vm.StatusText = "Monitorando em tempo real (500 ms + Event Logs + Monitores)...";
                UpdateStartStopButtonStyle();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Erro ao iniciar monitoramento:\n{ex.Message}", "GameSentinel",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else
        {
            await StopAndReportAsync();
        }
    }

    private async Task StopAndReportAsync()
    {
        if (!_coordinator.IsRunning) return;
        BtnStartStop.IsEnabled = false;
        _vm.StatusText = "Finalizando sessão e gerando relatório diagnóstico...";
        try
        {
            var session = await _coordinator.StopAsync([.. _detector.Incidents]);
            _vm.IsMonitoring = false;
            _tray.UpdateMonitoringState(false);
            UpdateStartStopButtonStyle();

            var reportData = await Task.Run(() => new RootCauseAnalyzer().Analyze(session));
            var files = await Task.Run(() => new ReportGenerator().Generate(reportData));
            _vm.LastReportPath = files.HtmlPath;
            _vm.StatusText = $"Relatório salvo em: {files.OutputDirectory}";

            OpenPath(files.HtmlPath);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Erro ao gerar relatório: {ex.Message}";
        }
        finally
        {
            BtnStartStop.IsEnabled = true;
        }
    }

    private void OnMarkClick(object sender, RoutedEventArgs e) => MarkFreeze("Botão na interface");

    private void MarkFreeze(string source)
    {
        if (!_coordinator.IsRunning) return;
        _coordinator.AddManualMarker($"Travamento/apagão marcado manualmente ({source})");
        _vm.StatusText = $"Marcação gravada na caixa-preta às {DateTime.Now:HH:mm:ss}!";
        try { System.Media.SystemSounds.Beep.Play(); } catch { }
    }

    private async void OnHistoricalClick(object sender, RoutedEventArgs e)
    {
        BtnHistorical.IsEnabled = false;
        _vm.StatusText = "Analisando últimos 30 dias do Windows Event Log e estado atual do PC...";
        try
        {
            var files = await Task.Run(() =>
            {
                var session = new HistoricalEventScanner().Scan(30);
                var data = new RootCauseAnalyzer().Analyze(session);
                return new ReportGenerator().Generate(data);
            });

            _vm.LastReportPath = files.HtmlPath;
            _vm.StatusText = $"Relatório histórico (30 dias) gerado em: {files.OutputDirectory}";
            OpenPath(files.HtmlPath);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Falha na análise histórica: {ex.Message}";
        }
        finally
        {
            BtnHistorical.IsEnabled = true;
        }
    }

    private void OnOpenReportsClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ReportGenerator.DefaultReportsRoot);
        OpenPath(ReportGenerator.DefaultReportsRoot);
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _tray.ShowBalloon("GameSentinel na bandeja", "Clique duas vezes no ícone para voltar ou use Ctrl+Shift+M para marcar travamentos.");
    }

    private void OnRestartAdminClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas"
            });
            _exiting = true;
            Close();
        }
        catch
        {
            _vm.StatusText = "Elevação para Administrador cancelada.";
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void UpdateStartStopButtonStyle()
    {
        BtnStartStop.Background = (SolidColorBrush)new BrushConverter().ConvertFromString(_vm.StartStopColor)!;
    }

    private static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
