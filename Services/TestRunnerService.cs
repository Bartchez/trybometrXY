using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrybometrXY.Models;

namespace TrybometrXY.Services
{
    /// <summary>
    /// Silnik realizacji testów tarcia: wykonuje zaimportowaną trajektorię DXF z zadaną prędkością [mm/s],
    /// przez zadaną liczbę powtórzeń, rejestrując zsynchronizowane próbki (enkodery XY + siła 3D)
    /// oraz pilnując limitu przeciążenia czujnika.
    /// </summary>
    public sealed class TestRunnerService
    {
        private readonly Esp32MotionService _motion;
        private readonly Gsv4UsbService _force;
        private readonly AppSettings _settings;

        private readonly object _dataLock = new();
        private readonly List<MeasurementSample> _samples = new();

        private CancellationTokenSource? _cts;
        private Stopwatch _stopwatch = new();

        private volatile bool _isRunning;
        private volatile bool _isRecording;
        private volatile int _currentCycle;
        private volatile int _totalCycles;
        private double _currentTargetX;
        private double _currentTargetY;
        private double _currentSpeedMmS;
        private double _totalPathMm;
        private double _cyclePathMm;
        private double _lastEncX;
        private double _lastEncY;
        private bool _hasLastEnc;

        public bool IsRunning => _isRunning;
        public bool IsRecording => _isRecording;
        public int CurrentCycle => _currentCycle;
        public int TotalCycles => _totalCycles;

        public event Action<string>? StatusChanged;
        public event Action<string>? LogMessage;
        public event Action<string>? OverloadTriggered;
        public event Action? TestCompleted;

        public TestRunnerService(Esp32MotionService motion, Gsv4UsbService force, AppSettings settings)
        {
            _motion = motion;
            _force = force;
            _settings = settings;

            _force.ReadingReceived += OnForceReading;
        }

        public List<MeasurementSample> GetSamplesSnapshot()
        {
            lock (_dataLock)
            {
                return new List<MeasurementSample>(_samples);
            }
        }

        public int SampleCount
        {
            get { lock (_dataLock) return _samples.Count; }
        }

        public void ClearData()
        {
            lock (_dataLock)
            {
                _samples.Clear();
                _totalPathMm = 0;
                _cyclePathMm = 0;
                _hasLastEnc = false;
            }
            _stopwatch.Reset();
        }

        /// <summary>
        /// Ręczna rejestracja pomiarów bez uruchamiania automatycznej trajektorii (np. podczas Jog).
        /// </summary>
        public void StartManualRecording()
        {
            if (_isRunning) return;
            ClearData();
            _currentCycle = 1;
            _totalCycles = 1;
            _stopwatch.Restart();
            _isRecording = true;
            StatusChanged?.Invoke("Rejestracja ręczna aktywna...");
            LogMessage?.Invoke("[POMIAR] Rozpoczęto rejestrację ręczną.");
        }

        public void StopManualRecording()
        {
            if (_isRunning) return;
            _isRecording = false;
            _stopwatch.Stop();
            StatusChanged?.Invoke($"Rejestracja zatrzymana ({SampleCount} próbek).");
            LogMessage?.Invoke($"[POMIAR] Zatrzymano rejestrację ręczną ({SampleCount} próbek).");
        }

        public async Task RunTrajectoryAsync(
            IReadOnlyList<TrajectoryPoint> trajectory,
            double speedMmPerSec,
            double returnSpeedMmPerSec,
            int repeatCount,
            bool pingPong)
        {
            if (_isRunning) return;
            if (trajectory == null || trajectory.Count < 2)
                throw new InvalidOperationException("Najpierw zaimportuj trajektorię z pliku DXF.");
            if (!_motion.IsConnected)
                throw new InvalidOperationException("Połącz się z ESP32-S3 (lub włącz Symulator ruchu).");

            ClearData();
            _isRunning = true;
            _totalCycles = Math.Max(1, repeatCount);
            _currentCycle = 0;
            _currentSpeedMmS = speedMmPerSec;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            _stopwatch.Restart();

            try
            {
                LogMessage?.Invoke($"[TEST] Start trajektorii: {trajectory.Count} pkt, v={speedMmPerSec:F2} mm/s ({speedMmPerSec / 1000.0:F4} m/s), powtórzenia={_totalCycles}, tryb={(pingPong ? "Tam i z powrotem" : "Powrót na start")}.");

                // Dojazd do punktu startowego przed 1. cyklem (bez rejestracji siły dojazdu)
                var pStart = trajectory[0];
                _currentTargetX = pStart.X;
                _currentTargetY = pStart.Y;
                StatusChanged?.Invoke($"Dojazd do startu ({pStart.X:F1}, {pStart.Y:F1}) mm...");
                await _motion.MoveToAsync(pStart.X, pStart.Y, Math.Max(speedMmPerSec, returnSpeedMmPerSec), ct);

                for (int cycle = 1; cycle <= _totalCycles; cycle++)
                {
                    ct.ThrowIfCancellationRequested();
                    _currentCycle = cycle;
                    lock (_dataLock)
                    {
                        _cyclePathMm = 0;
                        _hasLastEnc = false;
                    }

                    bool reverse = pingPong && (cycle % 2 == 0);
                    var points = reverse ? trajectory.Reverse().ToList() : trajectory.ToList();

                    // Jeśli nie ping-pong i to kolejny cykl, wróć szybko na start przed pomiarem
                    if (!pingPong && cycle > 1)
                    {
                        _isRecording = false;
                        StatusChanged?.Invoke($"Cykl {cycle}/{_totalCycles} — powrót do punktu startowego...");
                        await _motion.MoveToAsync(points[0].X, points[0].Y, returnSpeedMmPerSec, ct);
                        lock (_dataLock)
                        {
                            _cyclePathMm = 0;
                            _hasLastEnc = false;
                        }
                    }

                    _isRecording = true;
                    _currentSpeedMmS = speedMmPerSec;
                    StatusChanged?.Invoke($"Cykl {cycle}/{_totalCycles} — pomiar ({(reverse ? "powrotny" : "roboczy")}) @ {speedMmPerSec:F2} mm/s");

                    for (int i = 1; i < points.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var pt = points[i];
                        _currentTargetX = pt.X;
                        _currentTargetY = pt.Y;
                        await _motion.MoveToAsync(pt.X, pt.Y, speedMmPerSec, ct);
                    }

                    LogMessage?.Invoke($"[TEST] Zakończono cykl {cycle}/{_totalCycles} (próbek łącznie: {SampleCount}).");
                }

                _isRecording = false;
                StatusChanged?.Invoke($"Test zakończony pomyślnie ({_totalCycles} cykli, {SampleCount} próbek).");
                LogMessage?.Invoke($"[TEST] Zakończono wszystkie {_totalCycles} cykle.");
            }
            catch (OperationCanceledException)
            {
                _isRecording = false;
                StatusChanged?.Invoke($"Test przerwany ({SampleCount} próbek zapisanych w pamięci).");
                LogMessage?.Invoke("[TEST] Przerwano przez użytkownika lub zabezpieczenie.");
            }
            catch (Exception ex)
            {
                _isRecording = false;
                StatusChanged?.Invoke($"Błąd testu: {ex.Message}");
                LogMessage?.Invoke($"[TEST] Błąd: {ex.Message}");
            }
            finally
            {
                _isRunning = false;
                _isRecording = false;
                _stopwatch.Stop();
                _cts?.Dispose();
                _cts = null;
                TestCompleted?.Invoke();
            }
        }

        public void StopTest()
        {
            _isRecording = false;
            try { _cts?.Cancel(); } catch { }
            _motion.EmergencyStop();
        }

        private void OnForceReading(ForceReading f)
        {
            // Zabezpieczenie przed przeciążeniem czujnika 10 N — działa zawsze podczas ruchu!
            if (_settings.EnableOverloadStop && _motion.IsConnected && (_motion.Latest.IsMoving || _isRunning))
            {
                double limit = _settings.OverloadLimitN;
                double maxAxis = Math.Max(Math.Abs(f.Fx), Math.Max(Math.Abs(f.Fy), Math.Abs(f.Fz)));
                if (maxAxis >= limit || f.FMag >= limit * 1.15)
                {
                    StopTest();
                    string msg = $"PRZECIĄŻENIE CZUJNIKA! Wykryto siłę {maxAxis:F2} N (limit {limit:F2} N) — wykonano natychmiastowy STOP!";
                    LogMessage?.Invoke($"[ALARM] {msg}");
                    OverloadTriggered?.Invoke(msg);
                    return;
                }
            }

            if (!_isRecording) return;

            var m = _motion.Latest;
            double encX = m.EncoderX;
            double encY = m.EncoderY;

            lock (_dataLock)
            {
                if (_hasLastEnc)
                {
                    double dx = encX - _lastEncX;
                    double dy = encY - _lastEncY;
                    double ds = Math.Sqrt(dx * dx + dy * dy);
                    if (ds < 50.0) // filtracja skoków po zerowaniu
                    {
                        _totalPathMm += ds;
                        _cyclePathMm += ds;
                    }
                }
                _lastEncX = encX;
                _lastEncY = encY;
                _hasLastEnc = true;

                _samples.Add(new MeasurementSample
                {
                    TimeSeconds = _stopwatch.Elapsed.TotalSeconds,
                    Cycle = Math.Max(1, _currentCycle),
                    TargetX = _currentTargetX,
                    TargetY = _currentTargetY,
                    EncoderX = encX,
                    EncoderY = encY,
                    PathDistanceMm = _totalPathMm,
                    CycleDistanceMm = _cyclePathMm,
                    SpeedMmPerSec = _currentSpeedMmS,
                    Fx = f.Fx,
                    Fy = f.Fy,
                    Fz = f.Fz
                });
            }
        }
    }
}
