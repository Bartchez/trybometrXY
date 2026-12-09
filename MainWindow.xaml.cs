using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TrybometrXY.Controls;
using TrybometrXY.Models;
using TrybometrXY.Services;

namespace TrybometrXY
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly Gsv4UsbService _gsv;
        private readonly Esp32MotionService _esp;
        private readonly TestRunnerService _runner;

        private readonly DispatcherTimer _uiTimer;
        private readonly Stopwatch _liveClock = Stopwatch.StartNew();
        private readonly object _liveBufLock = new();
        private readonly List<(double t, ForceReading f)> _liveForceBuffer = new();

        private List<TrajectoryPoint> _loadedTrajectory = new();
        private string _loadedDxfName = "brak";

        private static readonly Brush BrushGreen = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        private static readonly Brush BrushRed = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        private static readonly Brush BrushAmber = new SolidColorBrush(Color.FromRgb(245, 158, 11));

        public MainWindow()
        {
            InitializeComponent();

            _settings = AppSettings.Load();
            _gsv = new Gsv4UsbService(_settings);
            _esp = new Esp32MotionService(_settings);
            _runner = new TestRunnerService(_esp, _gsv, _settings);

            _gsv.SetSimulationMotionProvider(() => _esp.GetCurrentVelocityState());

            // Zdarzenia logowania i statusów
            _gsv.LogMessage += AppendLog;
            _esp.LogMessage += AppendLog;
            _runner.LogMessage += AppendLog;

            _gsv.ConnectionChanged += (ok, label) => Dispatcher.Invoke(() =>
            {
                DotGsv.Fill = ok ? (_gsv.IsSimulated ? BrushAmber : BrushGreen) : BrushRed;
                BtnGsvConnect.Content = ok && !_gsv.IsSimulated ? "Rozłącz" : "Połącz";
                UpdateConnectionSummary();
            });

            _esp.ConnectionChanged += (ok, label) => Dispatcher.Invoke(() =>
            {
                DotEsp.Fill = ok ? (_esp.IsSimulated ? BrushAmber : BrushGreen) : BrushRed;
                BtnEspConnect.Content = ok && !_esp.IsSimulated ? "Rozłącz" : "Połącz";
                UpdateConnectionSummary();
            });

            _gsv.ReadingReceived += reading =>
            {
                double t = _liveClock.Elapsed.TotalSeconds;
                lock (_liveBufLock)
                {
                    _liveForceBuffer.Add((t, reading));
                    // Zachowaj ostatnie 20 sekund bufora podglądu na żywo
                    while (_liveForceBuffer.Count > 1200 || (_liveForceBuffer.Count > 2 && t - _liveForceBuffer[0].t > 20.0))
                        _liveForceBuffer.RemoveAt(0);
                }
            };

            _runner.StatusChanged += status => Dispatcher.Invoke(() => TxtStatusBar.Text = $"Status: {status}");
            _runner.OverloadTriggered += msg => Dispatcher.Invoke(() =>
            {
                MessageBox.Show(this, msg, "ALARM PRZECIĄŻENIA CZUJNIKA", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
            _runner.TestCompleted += () => Dispatcher.Invoke(() =>
            {
                BtnStartTest.IsEnabled = true;
                RefreshCharts();
            });

            InitComboBoxes();
            ApplySettingsToUi();
            RefreshComPorts();
            UpdateSpeedHint();

            // Timer odświeżania interfejsu i wykresów (~25 FPS)
            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            AppendLog("[SYSTEM] Uruchomiono TrybometrXY. Wykryte porty COM załadowane automatycznie.");
        }

        private void InitComboBoxes()
        {
            foreach (int b in new[] { 115200, 38400, 57600, 19200, 9600, 230400 })
                CmbGsvBaud.Items.Add(b);
            CmbGsvBaud.SelectedItem = _settings.GsvBaudRate;
            if (CmbGsvBaud.SelectedIndex < 0) CmbGsvBaud.SelectedIndex = 0;
        }

        private void ApplySettingsToUi()
        {
            var ic = CultureInfo.InvariantCulture;
            TxtSpeed.Text = _settings.SpeedMmPerSec.ToString("F2", ic);
            TxtReturnSpeed.Text = _settings.ReturnSpeedMmPerSec.ToString("F1", ic);
            TxtRepeats.Text = _settings.RepeatCount.ToString(ic);
            ChkPingPong.IsChecked = _settings.PingPongMode;
            ChkShiftOrigin.IsChecked = _settings.ShiftDxfToOrigin;

            TxtScaleFx.Text = _settings.FullScaleFx.ToString("F3", ic);
            TxtScaleFy.Text = _settings.FullScaleFy.ToString("F3", ic);
            TxtScaleFz.Text = _settings.FullScaleFz.ToString("F3", ic);
            TxtOverloadLimit.Text = _settings.OverloadLimitN.ToString("F2", ic);
            ChkOverloadStop.IsChecked = _settings.EnableOverloadStop;

            TxtStepsX.Text = _settings.StepsPerMmX.ToString("F2", ic);
            TxtStepsY.Text = _settings.StepsPerMmY.ToString("F2", ic);
            TxtEncCprX.Text = _settings.EncoderCountsPerMmX.ToString("F2", ic);
            TxtEncCprY.Text = _settings.EncoderCountsPerMmY.ToString("F2", ic);
            TxtDxfRes.Text = _settings.DxfStepResolutionMm.ToString("F2", ic);
        }

        private void RefreshComPorts()
        {
            var ports = SerialPort.GetPortNames().OrderBy(p => p).ToList();
            string prevGsv = CmbGsvPort.SelectedItem as string ?? _settings.GsvPort;
            string prevEsp = CmbEspPort.SelectedItem as string ?? _settings.EspPort;

            CmbGsvPort.Items.Clear();
            CmbEspPort.Items.Clear();

            foreach (var p in ports)
            {
                CmbGsvPort.Items.Add(p);
                CmbEspPort.Items.Add(p);
            }

            if (ports.Contains(prevGsv)) CmbGsvPort.SelectedItem = prevGsv;
            else if (ports.Contains("COM3")) CmbGsvPort.SelectedItem = "COM3";
            else if (ports.Count > 0) CmbGsvPort.SelectedIndex = 0;

            if (ports.Contains(prevEsp)) CmbEspPort.SelectedItem = prevEsp;
            else if (ports.Contains("COM4")) CmbEspPort.SelectedItem = "COM4";
            else if (ports.Count > 1) CmbEspPort.SelectedIndex = 1;
            else if (ports.Count > 0) CmbEspPort.SelectedIndex = 0;

            AppendLog($"[PORTY] Dostępne porty COM: {(ports.Count > 0 ? string.Join(", ", ports) : "brak")}");
        }

        private void UpdateConnectionSummary()
        {
            string g = _gsv.IsConnected ? (_gsv.IsSimulated ? "GSV:SIM" : $"GSV:{CmbGsvPort.SelectedItem}") : "GSV:OFF";
            string e = _esp.IsConnected ? (_esp.IsSimulated ? "ESP32:SIM" : $"ESP32:{CmbEspPort.SelectedItem}") : "ESP32:OFF";
            TxtConnectionSummary.Text = $"{g}  |  {e}";
        }

        private void UiTimer_Tick(object? sender, EventArgs e)
        {
            // Aktualizuj liczniki cyfrowe
            var f = _gsv.Latest;
            var m = _esp.Latest;

            TxtFx.Text = f.Fx.ToString("F3", CultureInfo.InvariantCulture);
            TxtFy.Text = f.Fy.ToString("F3", CultureInfo.InvariantCulture);
            TxtFz.Text = f.Fz.ToString("F3", CultureInfo.InvariantCulture);
            TxtFt.Text = f.Ft.ToString("F3", CultureInfo.InvariantCulture);
            TxtFMag.Text = f.FMag.ToString("F3", CultureInfo.InvariantCulture);
            TxtMu.Text = f.Mu.ToString("F3", CultureInfo.InvariantCulture);

            TxtEncX.Text = $"{m.EncoderX:F3} mm";
            TxtEncY.Text = $"{m.EncoderY:F3} mm";
            TxtFrameCounter.Text = $"Pomiar: {_runner.SampleCount} pkt | GSV: {_gsv.FramesReceived} ram.";

            ChartTrajectoryXy.SetLivePosition(m.EncoderX, m.EncoderY);

            RefreshCharts();
        }

        private void RefreshCharts()
        {
            var samples = _runner.GetSamplesSnapshot();
            if (samples.Count >= 2)
            {
                ChartForceTime.SetData(samples);
                ChartTrajectoryXy.SetEncoderSamples(samples);
                ChartForceTrajectory.SetSamples(samples);
            }
            else
            {
                List<(double t, ForceReading f)> liveCopy;
                lock (_liveBufLock)
                {
                    liveCopy = new List<(double t, ForceReading f)>(_liveForceBuffer);
                }
                ChartForceTime.SetLiveBuffer(liveCopy);
                ChartTrajectoryXy.SetEncoderSamples(Array.Empty<MeasurementSample>());
                ChartForceTrajectory.SetSamples(Array.Empty<MeasurementSample>());
            }
        }

        private void AppendLog(string text)
        {
            Dispatcher.BeginInvoke(() =>
            {
                TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}");
                if (TxtLog.Text.Length > 24000)
                    TxtLog.Text = TxtLog.Text[^16000..];
                TxtLog.ScrollToEnd();
            });
        }

        // ==================== OBSŁUGA POŁĄCZEŃ ====================

        private void BtnRefreshPorts_Click(object sender, RoutedEventArgs e) => RefreshComPorts();

        private void BtnGsvConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_gsv.IsConnected && !_gsv.IsSimulated)
            {
                _gsv.Disconnect();
                return;
            }
            string? port = CmbGsvPort.SelectedItem as string;
            if (string.IsNullOrEmpty(port))
            {
                MessageBox.Show(this, "Wybierz port COM dla wzmacniacza GSV-4USB.", "Brak portu", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            int baud = CmbGsvBaud.SelectedItem is int b ? b : 115200;
            _settings.GsvPort = port;
            _settings.GsvBaudRate = baud;
            _settings.Save();
            try
            {
                _gsv.ConnectHardware(port, baud);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Nie udało się otworzyć {port}:\n{ex.Message}", "Błąd GSV-4USB", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnGsvSim_Click(object sender, RoutedEventArgs e) => _gsv.ConnectSimulator();

        private void BtnGsvTare_Click(object sender, RoutedEventArgs e) => _gsv.Tare(8);

        private void BtnEspConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_esp.IsConnected && !_esp.IsSimulated)
            {
                _esp.Disconnect();
                return;
            }
            string? port = CmbEspPort.SelectedItem as string;
            if (string.IsNullOrEmpty(port))
            {
                MessageBox.Show(this, "Wybierz port COM dla ESP32-S3.", "Brak portu", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _settings.EspPort = port;
            _settings.Save();
            try
            {
                _esp.ConnectHardware(port, _settings.EspBaudRate);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Nie udało się otworzyć {port}:\n{ex.Message}", "Błąd ESP32-S3", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnEspSim_Click(object sender, RoutedEventArgs e) => _esp.ConnectSimulator();

        private void BtnEmergencyStop_Click(object sender, RoutedEventArgs e)
        {
            _runner.StopTest();
            TxtStatusBar.Text = "Status: ⛔ STOP AWARYJNY AKTYWOWANY!";
        }

        // ==================== DXF I PARAMETRY TESTU ====================

        private void BtnLoadDxf_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Wybierz plik trajektorii DXF",
                Filter = "Pliki CAD DXF (*.dxf)|*.dxf|Wszystkie pliki (*.*)|*.*"
            };
            string samplesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples");
            if (Directory.Exists(samplesDir)) dlg.InitialDirectory = samplesDir;

            if (dlg.ShowDialog(this) == true)
                LoadDxfFromPath(dlg.FileName);
        }

        private void BtnLoadSampleDxf_Click(object sender, RoutedEventArgs e)
        {
            string samplesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples");
            string file = Path.Combine(samplesDir, "przyklad_krzywa_sinus.dxf");
            if (!File.Exists(file))
            {
                // Jeśli uruchomione z katalogu źródeł
                file = Path.Combine(Environment.CurrentDirectory, "Samples", "przyklad_krzywa_sinus.dxf");
            }
            if (File.Exists(file))
            {
                LoadDxfFromPath(file);
            }
            else
            {
                MessageBox.Show(this, "Nie znaleziono pliku przykładowego w folderze Samples.", "Brak pliku", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void LoadDxfFromPath(string path)
        {
            try
            {
                double res = ParseDouble(TxtDxfRes.Text, 0.5);
                bool shift = ChkShiftOrigin.IsChecked == true;
                var parsed = DxfCurveParser.ParseFile(path, res, shift);

                _loadedTrajectory = parsed.Points;
                _loadedDxfName = Path.GetFileName(path);

                TxtDxfInfo.Text = $"{_loadedDxfName}\n{parsed.Summary}";
                TxtDxfInfo.Foreground = Brushes.LightGreen;

                ChartTrajectoryXy.SetTargetTrajectory(_loadedTrajectory);
                AppendLog($"[DXF] Wczytano '{_loadedDxfName}' ({parsed.Summary})");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Błąd wczytywania pliku DXF:\n{ex.Message}", "Błąd DXF", MessageBoxButton.OK, MessageBoxImage.Error);
                AppendLog($"[DXF] Błąd: {ex.Message}");
            }
        }

        private double GetSpeedMmPerSec()
        {
            double val = ParseDouble(TxtSpeed.Text, 10.0);
            bool isMetersPerSec = CmbSpeedUnit.SelectedIndex == 1;
            return isMetersPerSec ? val * 1000.0 : val;
        }

        private void UpdateSpeedHint()
        {
            if (TxtSpeedSiHint == null) return;
            double mmPerSec = GetSpeedMmPerSec();
            double mPerSec = mmPerSec / 1000.0;
            TxtSpeedSiHint.Text = $"= {mPerSec:F4} m/s  ({mmPerSec:F2} mm/s)";
        }

        private void TxtSpeed_TextChanged(object sender, TextChangedEventArgs e) => UpdateSpeedHint();
        private void CmbSpeedUnit_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSpeedHint();

        private async void BtnStartTest_Click(object sender, RoutedEventArgs e)
        {
            if (_loadedTrajectory.Count < 2)
            {
                MessageBox.Show(this, "Najpierw wczytaj trajektorię z pliku .DXF (lub kliknij 'Przykład DXF').", "Brak trajektorii", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!_esp.IsConnected)
            {
                MessageBox.Show(this, "Najpierw połącz się z ESP32-S3 (lub włącz przycisk 'Symulacja' przy ESP32-S3).", "Brak połączenia", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!_gsv.IsConnected)
            {
                var res = MessageBox.Show(this, "Siłomierz GSV-4USB nie jest podłączony. Uruchomić symulację siły na czas testu?", "Brak siłomierza", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (res == MessageBoxResult.Yes) _gsv.ConnectSimulator();
            }

            double speedMmS = Math.Clamp(GetSpeedMmPerSec(), 0.05, 500.0);
            double retSpeed = Math.Clamp(ParseDouble(TxtReturnSpeed.Text, 25.0), 0.1, 500.0);
            int repeats = Math.Clamp(ParseInt(TxtRepeats.Text, 1), 1, 1000);
            bool pingPong = ChkPingPong.IsChecked == true;

            _settings.SpeedMmPerSec = speedMmS;
            _settings.ReturnSpeedMmPerSec = retSpeed;
            _settings.RepeatCount = repeats;
            _settings.PingPongMode = pingPong;
            _settings.Save();

            BtnStartTest.IsEnabled = false;
            try
            {
                await _runner.RunTrajectoryAsync(_loadedTrajectory, speedMmS, retSpeed, repeats, pingPong);
            }
            catch (Exception ex)
            {
                BtnStartTest.IsEnabled = true;
                MessageBox.Show(this, ex.Message, "Błąd uruchomienia", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnStopTest_Click(object sender, RoutedEventArgs e) => _runner.StopTest();

        private void BtnManualRec_Click(object sender, RoutedEventArgs e)
        {
            if (_runner.IsRunning) return;
            if (!_runner.IsRecording)
            {
                _runner.StartManualRecording();
                BtnManualRec.Content = "⏹ Stop nagrywania";
                BtnManualRec.Background = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            }
            else
            {
                _runner.StopManualRecording();
                BtnManualRec.Content = "● Nagrywaj ręcznie";
                BtnManualRec.Background = new SolidColorBrush(Color.FromRgb(42, 52, 71));
            }
        }

        private void BtnClearData_Click(object sender, RoutedEventArgs e)
        {
            _runner.ClearData();
            lock (_liveBufLock) _liveForceBuffer.Clear();
            RefreshCharts();
            AppendLog("[POMIAR] Wyczyszczono dane wykresów.");
        }

        private void BtnExportExcel_Click(object sender, RoutedEventArgs e)
        {
            var samples = _runner.GetSamplesSnapshot();
            if (samples.Count == 0)
            {
                MessageBox.Show(this, "Brak zarejestrowanych próbek do zapisania. Uruchom test lub nagrywanie ręczne.", "Brak danych", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new SaveFileDialog
            {
                Title = "Zapisz pomiary do pliku CSV (Excel)",
                Filter = "Plik CSV dla Excela (*.csv)|*.csv",
                FileName = $"pomiar_tarcia_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (dlg.ShowDialog(this) == true)
            {
                try
                {
                    var (dataPath, summaryPath) = ExcelCsvExporter.ExportForExcel(
                        dlg.FileName, samples, _loadedDxfName, GetSpeedMmPerSec());
                    AppendLog($"[EKSPORT] Zapisano {samples.Count} próbek: {dataPath}");
                    AppendLog($"[EKSPORT] Zapisano podsumowanie cykli: {summaryPath}");
                    MessageBox.Show(this,
                        $"Zapisano {samples.Count} próbek pomiarowych!\n\nPlik danych:\n{dataPath}\n\nPodsumowanie cykli:\n{summaryPath}\n\nPliki mają separator ';' i kodowanie UTF-8 BOM — otworzą się w Excelu od razu w kolumnach.",
                        "Eksport zakończony", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Błąd zapisu pliku:\n{ex.Message}", "Błąd eksportu", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        // ==================== STEROWANIE RĘCZNE (JOG) ====================

        private double GetJogStep()
        {
            if (CmbJogStep.SelectedItem is ComboBoxItem item && item.Content is string s)
                return ParseDouble(s, 5.0);
            return 5.0;
        }

        private async void RunJog(double dx, double dy)
        {
            if (!_esp.IsConnected)
            {
                MessageBox.Show(this, "Najpierw połącz ESP32-S3 (lub włącz Symulację).", "Brak połączenia", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_runner.IsRunning) return;
            try
            {
                await _esp.JogAsync(dx, dy, Math.Max(1.0, GetSpeedMmPerSec()));
            }
            catch { }
        }

        private void BtnJogXPlus_Click(object sender, RoutedEventArgs e) => RunJog(GetJogStep(), 0);
        private void BtnJogXMinus_Click(object sender, RoutedEventArgs e) => RunJog(-GetJogStep(), 0);
        private void BtnJogYPlus_Click(object sender, RoutedEventArgs e) => RunJog(0, GetJogStep());
        private void BtnJogYMinus_Click(object sender, RoutedEventArgs e) => RunJog(0, -GetJogStep());
        private void BtnZeroXy_Click(object sender, RoutedEventArgs e) => _esp.ZeroPosition();
        private void BtnEnableMotors_Click(object sender, RoutedEventArgs e) => _esp.SetMotorsEnabled(true);
        private void BtnDisableMotors_Click(object sender, RoutedEventArgs e) => _esp.SetMotorsEnabled(false);

        private async void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            if (!_esp.IsConnected || _runner.IsRunning) return;
            TxtStatusBar.Text = "Status: Bazowanie osi X/Y (HOME)...";
            try
            {
                await _esp.HomeAsync();
                TxtStatusBar.Text = "Status: Bazowanie zakończone (0, 0) mm.";
            }
            catch { }
        }

        // ==================== KALIBRACJA I OPCJE WYKRESÓW ====================

        private void BtnSaveCalibration_Click(object sender, RoutedEventArgs e)
        {
            _settings.FullScaleFx = ParseDouble(TxtScaleFx.Text, 10.0);
            _settings.FullScaleFy = ParseDouble(TxtScaleFy.Text, 10.0);
            _settings.FullScaleFz = ParseDouble(TxtScaleFz.Text, 10.0);
            _settings.OverloadLimitN = ParseDouble(TxtOverloadLimit.Text, 9.0);
            _settings.EnableOverloadStop = ChkOverloadStop.IsChecked == true;
            _settings.StepsPerMmX = ParseDouble(TxtStepsX.Text, 320.0);
            _settings.StepsPerMmY = ParseDouble(TxtStepsY.Text, 320.0);
            _settings.EncoderCountsPerMmX = ParseDouble(TxtEncCprX.Text, 800.0);
            _settings.EncoderCountsPerMmY = ParseDouble(TxtEncCprY.Text, 800.0);
            _settings.DxfStepResolutionMm = ParseDouble(TxtDxfRes.Text, 0.5);

            _settings.Save();
            _esp.SendConfig();
            AppendLog("[KALIBRACJA] Zapisano ustawienia i wysłano przeliczniki do ESP32-S3.");
        }

        private void ChartOptionsChanged(object sender, RoutedEventArgs e)
        {
            if (ChartForceTime == null) return;
            ChartForceTime.ShowFx = ChkShowFx.IsChecked == true;
            ChartForceTime.ShowFy = ChkShowFy.IsChecked == true;
            ChartForceTime.ShowFz = ChkShowFz.IsChecked == true;
            ChartForceTime.ShowFt = ChkShowFt.IsChecked == true;
            ChartForceTime.ShowFMag = ChkShowFMag.IsChecked == true;
            ChartForceTime.InvalidateVisual();
        }

        private void ForceTrajOptionsChanged(object sender, EventArgs e)
        {
            if (ChartForceTrajectory == null || CmbForceTrajMode == null || CmbForceMetric == null) return;
            ChartForceTrajectory.Mode = CmbForceTrajMode.SelectedIndex == 0
                ? ForceTrajectoryMode.HeatmapXY
                : ForceTrajectoryMode.ForceVsDistance;

            ChartForceTrajectory.Metric = CmbForceMetric.SelectedIndex switch
            {
                1 => ForceMetric.Fx,
                2 => ForceMetric.Fy,
                3 => ForceMetric.Fz,
                4 => ForceMetric.FMag,
                5 => ForceMetric.Mu,
                _ => ForceMetric.Ft
            };

            ChartForceTrajectory.ShowForceVectors = ChkForceVectors.IsChecked == true;
            ChkForceVectors.Visibility = ChartForceTrajectory.Mode == ForceTrajectoryMode.HeatmapXY
                ? Visibility.Visible
                : Visibility.Collapsed;

            ChartForceTrajectory.InvalidateVisual();
        }

        // ==================== KOMENDY RĘCZNE DO ESP32 ====================

        private void BtnPingEsp_Click(object sender, RoutedEventArgs e) => _esp.SendPing();

        private void BtnSendManualCmd_Click(object sender, RoutedEventArgs e)
        {
            string cmd = TxtManualCmd.Text.Trim();
            if (string.IsNullOrEmpty(cmd)) return;
            _esp.SendRawLine(cmd);
            TxtManualCmd.Clear();
        }

        private static double ParseDouble(string s, double fallback)
        {
            s = s.Trim().Replace(',', '.');
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
        }

        private static int ParseInt(string s, int fallback) =>
            int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _uiTimer.Stop();
            _runner.StopTest();
            _gsv.Dispose();
            _esp.Dispose();
            _settings.Save();
        }
    }
}
