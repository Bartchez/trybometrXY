using System;
using System.Globalization;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using TrybometrXY.Models;

namespace TrybometrXY.Services
{
    /// <summary>
    /// Komunikacja USB-Serial z ESP32-S3 (sterowanie TB6600 + sprzętowy odczyt enkoderów PCNT)
    /// oraz precyzyjny symulator ruchu 2D do testów bez podłączonych silników.
    /// </summary>
    public sealed class Esp32MotionService : IDisposable
    {
        private SerialPort? _port;
        private CancellationTokenSource? _cts;
        private Task? _workerTask;
        private readonly object _writeLock = new();

        // Synchronizacja zakończenia komendy MOVE/JOG/HOME
        private TaskCompletionSource<bool>? _moveDoneTcs;
        private readonly object _tcsLock = new();

        // Stan symulatora 2D
        private readonly object _simLock = new();
        private double _simX, _simY;
        private double _simTargetX, _simTargetY;
        private double _simSpeed = 10.0;
        private double _simVx, _simVy;
        private bool _simMoving;

        public bool IsConnected { get; private set; }
        public bool IsSimulated { get; private set; }
        public MotionState Latest { get; private set; } = new();
        public AppSettings Settings { get; set; }

        public event Action<MotionState>? MotionUpdated;
        public event Action<string>? LogMessage;
        public event Action<bool, string>? ConnectionChanged;

        public Esp32MotionService(AppSettings settings)
        {
            Settings = settings;
        }

        public (double vx, double vy, double x, double y, bool moving) GetCurrentVelocityState()
        {
            lock (_simLock)
            {
                return (_simVx, _simVy, Latest.EncoderX, Latest.EncoderY, Latest.IsMoving);
            }
        }

        public void ConnectHardware(string portName, int baudRate = 115200)
        {
            Disconnect();
            try
            {
                _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = 250,
                    WriteTimeout = 250,
                    NewLine = "\n",
                    DtrEnable = false,
                    RtsEnable = false
                };
                _port.Open();
                _port.DiscardInBuffer();

                IsConnected = true;
                IsSimulated = false;

                _cts = new CancellationTokenSource();
                _workerTask = Task.Run(() => HardwareReadLoop(_cts.Token));

                LogMessage?.Invoke($"[ESP32-S3] Otwarto port {portName} @ {baudRate} baud.");
                ConnectionChanged?.Invoke(true, $"ESP32-S3 ({portName})");

                // Wyślij PING i konfigurację skali
                SendRawLine("PING");
                SendConfig();
            }
            catch (Exception ex)
            {
                Disconnect();
                LogMessage?.Invoke($"[ESP32-S3] Błąd połączenia ({portName}): {ex.Message}");
                ConnectionChanged?.Invoke(false, $"Błąd: {ex.Message}");
                throw;
            }
        }

        public void ConnectSimulator()
        {
            Disconnect();
            IsConnected = true;
            IsSimulated = true;
            lock (_simLock)
            {
                _simX = _simY = _simTargetX = _simTargetY = 0;
                _simVx = _simVy = 0;
                _simMoving = false;
            }

            _cts = new CancellationTokenSource();
            _workerTask = Task.Run(() => SimulatorLoop(_cts.Token));

            LogMessage?.Invoke("[ESP32-S3] Uruchomiono tryb SYMULACJI ruchu 2D i enkoderów.");
            ConnectionChanged?.Invoke(true, "ESP32-S3 (Symulacja)");
        }

        public void Disconnect()
        {
            CancelPendingMove();
            try
            {
                _cts?.Cancel();
                _workerTask?.Wait(500);
            }
            catch { }

            try
            {
                if (_port != null)
                {
                    if (_port.IsOpen) _port.Close();
                    _port.Dispose();
                    _port = null;
                }
            }
            catch { }

            _cts?.Dispose();
            _cts = null;
            _workerTask = null;

            bool wasConnected = IsConnected;
            IsConnected = false;
            IsSimulated = false;
            if (wasConnected)
            {
                LogMessage?.Invoke("[ESP32-S3] Rozłączono.");
                ConnectionChanged?.Invoke(false, "Rozłączony");
            }
        }

        public void SendConfig()
        {
            if (!IsConnected || IsSimulated) return;
            var ic = CultureInfo.InvariantCulture;
            SendRawLine(string.Format(ic, "CFG SX{0:F3} SY{1:F3} EX{2:F3} EY{3:F3}",
                Settings.StepsPerMmX, Settings.StepsPerMmY,
                Settings.EncoderCountsPerMmX, Settings.EncoderCountsPerMmY));
        }

        public void SendPing()
        {
            if (!IsConnected) return;
            if (IsSimulated)
            {
                LogMessage?.Invoke("[ESP32-S3 SIM] PONG TRYBOMETR_XY_SIM");
                return;
            }
            SendRawLine("PING");
        }

        public void ZeroPosition()
        {
            if (!IsConnected) return;
            if (IsSimulated)
            {
                lock (_simLock)
                {
                    _simX = _simY = _simTargetX = _simTargetY = 0;
                    _simMoving = false;
                    _simVx = _simVy = 0;
                }
                LogMessage?.Invoke("[ESP32-S3 SIM] Wyzerowano pozycję XY i enkodery.");
                return;
            }
            SendRawLine("ZERO");
        }

        public void SetMotorsEnabled(bool enabled)
        {
            if (!IsConnected) return;
            if (IsSimulated)
            {
                LogMessage?.Invoke($"[ESP32-S3 SIM] Silniki {(enabled ? "WŁĄCZONE" : "WYŁĄCZONE (wolny wał)")}.");
                return;
            }
            SendRawLine(enabled ? "ENA 1" : "ENA 0");
        }

        public async Task HomeAsync(CancellationToken ct = default)
        {
            if (!IsConnected) return;
            if (IsSimulated)
            {
                await MoveToAsync(0, 0, Math.Max(15.0, Settings.ReturnSpeedMmPerSec), ct);
                ZeroPosition();
                LogMessage?.Invoke("[ESP32-S3 SIM] Bazowanie (HOME) zakończone.");
                return;
            }

            var tcs = CreateMoveWaiter();
            SendRawLine("HOME");
            using var reg = ct.Register(() => { EmergencyStop(); tcs.TrySetCanceled(); });
            await tcs.Task;
        }

        public async Task JogAsync(double dxMm, double dyMm, double speedMmPerSec, CancellationToken ct = default)
        {
            double tx = Latest.EncoderX + dxMm;
            double ty = Latest.EncoderY + dyMm;
            await MoveToAsync(tx, ty, speedMmPerSec, ct);
        }

        public async Task MoveToAsync(double targetXmm, double targetYmm, double speedMmPerSec, CancellationToken ct = default)
        {
            if (!IsConnected) return;
            speedMmPerSec = Math.Clamp(speedMmPerSec, 0.05, 500.0);

            if (IsSimulated)
            {
                var tcs = CreateMoveWaiter();
                lock (_simLock)
                {
                    _simTargetX = targetXmm;
                    _simTargetY = targetYmm;
                    _simSpeed = speedMmPerSec;
                    _simMoving = true;
                }
                using var reg = ct.Register(() => { EmergencyStop(); tcs.TrySetCanceled(); });
                await tcs.Task;
                return;
            }

            var hwTcs = CreateMoveWaiter();
            var ic = CultureInfo.InvariantCulture;
            SendRawLine(string.Format(ic, "MOVE X{0:F3} Y{1:F3} V{2:F3}", targetXmm, targetYmm, speedMmPerSec));
            using var hwReg = ct.Register(() => { EmergencyStop(); hwTcs.TrySetCanceled(); });
            await hwTcs.Task;
        }

        public void EmergencyStop()
        {
            if (IsSimulated)
            {
                lock (_simLock)
                {
                    _simTargetX = _simX;
                    _simTargetY = _simY;
                    _simMoving = false;
                    _simVx = _simVy = 0;
                }
                CompletePendingMove(false);
                LogMessage?.Invoke("[ESP32-S3 SIM] STOP awaryjny!");
                return;
            }

            if (_port != null && _port.IsOpen)
            {
                SendRawLine("STOP");
            }
            CompletePendingMove(false);
            LogMessage?.Invoke("[ESP32-S3] Wysłano STOP awaryjny!");
        }

        public void SendRawLine(string line)
        {
            if (_port == null || !_port.IsOpen) return;
            try
            {
                lock (_writeLock)
                {
                    _port.WriteLine(line);
                }
                if (!line.StartsWith("MOVE"))
                    LogMessage?.Invoke($"[TX -> ESP32] {line}");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"[ESP32-S3] Błąd wysyłania '{line}': {ex.Message}");
            }
        }

        private TaskCompletionSource<bool> CreateMoveWaiter()
        {
            lock (_tcsLock)
            {
                _moveDoneTcs?.TrySetResult(false);
                _moveDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _moveDoneTcs;
            }
        }

        private void CompletePendingMove(bool success)
        {
            lock (_tcsLock)
            {
                _moveDoneTcs?.TrySetResult(success);
                _moveDoneTcs = null;
            }
        }

        private void CancelPendingMove()
        {
            lock (_tcsLock)
            {
                _moveDoneTcs?.TrySetCanceled();
                _moveDoneTcs = null;
            }
        }

        private void HardwareReadLoop(CancellationToken ct)
        {
            var ic = CultureInfo.InvariantCulture;
            while (!ct.IsCancellationRequested && _port != null && _port.IsOpen)
            {
                try
                {
                    string line = _port.ReadLine().Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    if (line.StartsWith("POS ", StringComparison.Ordinal))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 6 &&
                            double.TryParse(parts[1], NumberStyles.Float, ic, out double ex) &&
                            double.TryParse(parts[2], NumberStyles.Float, ic, out double ey) &&
                            double.TryParse(parts[3], NumberStyles.Float, ic, out double sx) &&
                            double.TryParse(parts[4], NumberStyles.Float, ic, out double sy))
                        {
                            bool moving = parts[5] == "1";
                            bool lx = parts.Length >= 7 && parts[6] == "1";
                            bool ly = parts.Length >= 8 && parts[7] == "1";

                            var prev = Latest;
                            double dt = Math.Max(0.005, (DateTime.Now - prev.Timestamp).TotalSeconds);
                            lock (_simLock)
                            {
                                _simVx = (ex - prev.EncoderX) / dt;
                                _simVy = (ey - prev.EncoderY) / dt;
                            }

                            var state = new MotionState
                            {
                                EncoderX = ex,
                                EncoderY = ey,
                                StepperX = sx,
                                StepperY = sy,
                                IsMoving = moving,
                                LimitX = lx,
                                LimitY = ly,
                                Timestamp = DateTime.Now
                            };
                            Latest = state;
                            MotionUpdated?.Invoke(state);
                        }
                    }
                    else if (line.StartsWith("DONE", StringComparison.Ordinal) ||
                             line.StartsWith("OK HOME", StringComparison.Ordinal))
                    {
                        CompletePendingMove(true);
                    }
                    else
                    {
                        LogMessage?.Invoke($"[RX <- ESP32] {line}");
                    }
                }
                catch (TimeoutException) { }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        LogMessage?.Invoke($"[ESP32-S3] Błąd odczytu: {ex.Message}");
                        Thread.Sleep(100);
                    }
                }
            }
        }

        private void SimulatorLoop(CancellationToken ct)
        {
            const double dt = 0.02; // 50 Hz
            var rng = new Random();

            while (!ct.IsCancellationRequested)
            {
                bool finished = false;
                double ex, ey, sx, sy;
                bool moving;

                lock (_simLock)
                {
                    if (_simMoving)
                    {
                        double dx = _simTargetX - _simX;
                        double dy = _simTargetY - _simY;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        double step = _simSpeed * dt;

                        if (dist <= step || dist < 1e-5)
                        {
                            _simX = _simTargetX;
                            _simY = _simTargetY;
                            _simVx = 0;
                            _simVy = 0;
                            _simMoving = false;
                            finished = true;
                        }
                        else
                        {
                            double ux = dx / dist;
                            double uy = dy / dist;
                            _simVx = ux * _simSpeed;
                            _simVy = uy * _simSpeed;
                            _simX += ux * step;
                            _simY += uy * step;
                        }
                    }
                    else
                    {
                        _simVx = 0;
                        _simVy = 0;
                    }

                    sx = _simX;
                    sy = _simY;
                    // Minimalny szum enkodera (~0.01 mm) dla realizmu podglądu
                    ex = _simX + (rng.NextDouble() - 0.5) * 0.015;
                    ey = _simY + (rng.NextDouble() - 0.5) * 0.015;
                    moving = _simMoving;
                }

                var state = new MotionState
                {
                    EncoderX = ex,
                    EncoderY = ey,
                    StepperX = sx,
                    StepperY = sy,
                    IsMoving = moving,
                    LimitX = false,
                    LimitY = false,
                    Timestamp = DateTime.Now
                };

                Latest = state;
                MotionUpdated?.Invoke(state);

                if (finished)
                    CompletePendingMove(true);

                Thread.Sleep((int)(dt * 1000));
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
