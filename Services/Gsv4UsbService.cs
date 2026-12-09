using System;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using TrybometrXY.Models;

namespace TrybometrXY.Services
{
    /// <summary>
    /// Obsługa wzmacniacza ME-Meßsysteme GSV-4USB (ramki binarne 11-bajtowe: 0xA5 + 4x uint16 BE + 0x0D 0x0A)
    /// oraz wbudowany tryb symulacji do testów stanowiska.
    /// </summary>
    public sealed class Gsv4UsbService : IDisposable
    {
        private SerialPort? _port;
        private CancellationTokenSource? _cts;
        private Task? _readTask;

        private readonly object _tareLock = new();
        private double _zeroFx;
        private double _zeroFy;
        private double _zeroFz;
        private double _lastRawFx;
        private double _lastRawFy;
        private double _lastRawFz;
        private bool _tareRequested;
        private int _tareSamplesRemaining;
        private double _tareAccX, _tareAccY, _tareAccZ;
        private int _tareSampleTotal;

        // Stan symulatora (pobierany z ruchu osi dla realistycznego tarcia)
        private Func<(double vx, double vy, double x, double y, bool moving)>? _simMotionProvider;

        public bool IsConnected { get; private set; }
        public bool IsSimulated { get; private set; }
        public ForceReading Latest { get; private set; } = new();
        public long FramesReceived { get; private set; }

        public AppSettings Settings { get; set; }

        public event Action<ForceReading>? ReadingReceived;
        public event Action<string>? LogMessage;
        public event Action<bool, string>? ConnectionChanged;

        public Gsv4UsbService(AppSettings settings)
        {
            Settings = settings;
        }

        public void SetSimulationMotionProvider(Func<(double vx, double vy, double x, double y, bool moving)> provider)
        {
            _simMotionProvider = provider;
        }

        public void ConnectHardware(string portName, int baudRate = 115200)
        {
            Disconnect();
            try
            {
                _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = 200,
                    WriteTimeout = 200,
                    ReadBufferSize = 16384
                };
                _port.Open();
                _port.DiscardInBuffer();

                IsConnected = true;
                IsSimulated = false;
                FramesReceived = 0;

                _cts = new CancellationTokenSource();
                _readTask = Task.Run(() => HardwareReadLoop(_cts.Token));

                LogMessage?.Invoke($"[GSV-4USB] Połączono z {portName} @ {baudRate} baud.");
                ConnectionChanged?.Invoke(true, $"GSV-4USB ({portName})");
            }
            catch (Exception ex)
            {
                Disconnect();
                LogMessage?.Invoke($"[GSV-4USB] Błąd połączenia ({portName}): {ex.Message}");
                ConnectionChanged?.Invoke(false, $"Błąd: {ex.Message}");
                throw;
            }
        }

        public void ConnectSimulator()
        {
            Disconnect();
            IsConnected = true;
            IsSimulated = true;
            FramesReceived = 0;
            _zeroFx = _zeroFy = _zeroFz = 0;

            _cts = new CancellationTokenSource();
            _readTask = Task.Run(() => SimulatorLoop(_cts.Token));

            LogMessage?.Invoke("[GSV-4USB] Uruchomiono tryb SYMULACJI czujnika 3-osiowego (10 N).");
            ConnectionChanged?.Invoke(true, "GSV-4USB (Symulacja)");
        }

        public void Disconnect()
        {
            try
            {
                _cts?.Cancel();
                _readTask?.Wait(500);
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
            _readTask = null;

            bool wasConnected = IsConnected;
            IsConnected = false;
            IsSimulated = false;
            if (wasConnected)
            {
                LogMessage?.Invoke("[GSV-4USB] Rozłączono.");
                ConnectionChanged?.Invoke(false, "Rozłączony");
            }
        }

        /// <summary>
        /// Tarowanie (zerowanie) wszystkich 3 osi siły na podstawie uśrednienia kolejnych próbek.
        /// </summary>
        public void Tare(int sampleCount = 8)
        {
            lock (_tareLock)
            {
                if (!IsConnected)
                {
                    _zeroFx = _lastRawFx;
                    _zeroFy = _lastRawFy;
                    _zeroFz = _lastRawFz;
                    return;
                }
                _tareAccX = _tareAccY = _tareAccZ = 0;
                _tareSampleTotal = Math.Max(1, sampleCount);
                _tareSamplesRemaining = _tareSampleTotal;
                _tareRequested = true;
            }
            LogMessage?.Invoke($"[GSV-4USB] Rozpoczęto tarowanie ({sampleCount} próbek)...");
        }

        public void ResetTare()
        {
            lock (_tareLock)
            {
                _zeroFx = _zeroFy = _zeroFz = 0;
                _tareRequested = false;
            }
            LogMessage?.Invoke("[GSV-4USB] Wyzerowano offset tarowania.");
        }

        public void SendStartTransmission()
        {
            try
            {
                if (_port != null && _port.IsOpen)
                {
                    _port.Write(new byte[] { 0x24 }, 0, 1);
                    LogMessage?.Invoke("[GSV-4USB] Wysłano komendę Start Transmission (0x24).");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"[GSV-4USB] Błąd wysyłania 0x24: {ex.Message}");
            }
        }

        private void HardwareReadLoop(CancellationToken ct)
        {
            var ring = new byte[4096];
            int count = 0;
            var temp = new byte[512];
            var startTime = DateTime.UtcNow;
            bool sentStartCmd = false;

            while (!ct.IsCancellationRequested && _port != null && _port.IsOpen)
            {
                try
                {
                    int avail = _port.BytesToRead;
                    if (avail <= 0)
                    {
                        if (!sentStartCmd && FramesReceived == 0 && (DateTime.UtcNow - startTime).TotalMilliseconds > 600)
                        {
                            sentStartCmd = true;
                            SendStartTransmission();
                        }
                        Thread.Sleep(5);
                        continue;
                    }

                    int toRead = Math.Min(avail, temp.Length);
                    int read = _port.Read(temp, 0, toRead);
                    if (read <= 0) continue;

                    if (count + read > ring.Length)
                    {
                        // Przesuń bufor przy przepełnieniu
                        int keep = Math.Min(count, 64);
                        Buffer.BlockCopy(ring, count - keep, ring, 0, keep);
                        count = keep;
                    }
                    Buffer.BlockCopy(temp, 0, ring, count, read);
                    count += read;

                    // Parsuj ramki 11-bajtowe: [0]=0xA5, [1..8]=4x uint16 BE, [9]=0x0D, [10]=0x0A
                    int idx = 0;
                    while (idx <= count - 11)
                    {
                        if (ring[idx] == 0xA5 && ring[idx + 9] == 0x0D && ring[idx + 10] == 0x0A)
                        {
                            ushort r1 = (ushort)((ring[idx + 1] << 8) | ring[idx + 2]);
                            ushort r2 = (ushort)((ring[idx + 3] << 8) | ring[idx + 4]);
                            ushort r3 = (ushort)((ring[idx + 5] << 8) | ring[idx + 6]);
                            ushort r4 = (ushort)((ring[idx + 7] << 8) | ring[idx + 8]);

                            ProcessRawChannels(r1, r2, r3, r4);
                            idx += 11;
                        }
                        else
                        {
                            idx++;
                        }
                    }

                    if (idx > 0)
                    {
                        int remaining = count - idx;
                        if (remaining > 0)
                            Buffer.BlockCopy(ring, idx, ring, 0, remaining);
                        count = remaining;
                    }
                }
                catch (TimeoutException)
                {
                    // normalne
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        LogMessage?.Invoke($"[GSV-4USB] Błąd odczytu: {ex.Message}");
                        Thread.Sleep(100);
                    }
                }
            }
        }

        private void ProcessRawChannels(ushort r1, ushort r2, ushort r3, ushort r4)
        {
            // GSV-4: 0x8000 (32768) = 0, pełna skala +-32768
            double n1 = (r1 - 32768.0) / 32768.0;
            double n2 = (r2 - 32768.0) / 32768.0;
            double n3 = (r3 - 32768.0) / 32768.0;
            double n4 = (r4 - 32768.0) / 32768.0;

            double rawFx = n1 * Settings.FullScaleFx;
            double rawFy = n2 * Settings.FullScaleFy;
            double rawFz = n3 * Settings.FullScaleFz;
            double rawF4 = n4 * 10.0;

            double fx, fy, fz;
            lock (_tareLock)
            {
                _lastRawFx = rawFx;
                _lastRawFy = rawFy;
                _lastRawFz = rawFz;

                if (_tareRequested)
                {
                    _tareAccX += rawFx;
                    _tareAccY += rawFy;
                    _tareAccZ += rawFz;
                    _tareSamplesRemaining--;
                    if (_tareSamplesRemaining <= 0)
                    {
                        _zeroFx = _tareAccX / _tareSampleTotal;
                        _zeroFy = _tareAccY / _tareSampleTotal;
                        _zeroFz = _tareAccZ / _tareSampleTotal;
                        _tareRequested = false;
                        LogMessage?.Invoke($"[GSV-4USB] Tarowanie zakończone (offset: X={_zeroFx:F3} N, Y={_zeroFy:F3} N, Z={_zeroFz:F3} N).");
                    }
                }

                double dx = rawFx - _zeroFx;
                double dy = rawFy - _zeroFy;
                double dz = rawFz - _zeroFz;

                if (Settings.UseCalibrationMatrix && Settings.Matrix3x3 is { Length: 9 } m)
                {
                    fx = m[0] * dx + m[1] * dy + m[2] * dz;
                    fy = m[3] * dx + m[4] * dy + m[5] * dz;
                    fz = m[6] * dx + m[7] * dy + m[8] * dz;
                }
                else
                {
                    fx = dx;
                    fy = dy;
                    fz = dz;
                }
            }

            var reading = new ForceReading
            {
                Fx = fx,
                Fy = fy,
                Fz = fz,
                F4 = rawF4,
                Raw1 = r1,
                Raw2 = r2,
                Raw3 = r3,
                Timestamp = DateTime.Now
            };

            Latest = reading;
            FramesReceived++;
            ReadingReceived?.Invoke(reading);
        }

        private void SimulatorLoop(CancellationToken ct)
        {
            var rng = new Random();
            double moveElapsed = 0;
            bool wasMoving = false;
            const double dt = 0.02; // 50 Hz

            while (!ct.IsCancellationRequested)
            {
                var (vx, vy, x, y, moving) = _simMotionProvider?.Invoke() ?? (0, 0, 0, 0, false);

                if (moving && !wasMoving) moveElapsed = 0;
                if (moving) moveElapsed += dt;
                wasMoving = moving;

                // Symulacja obciążenia normalnego Fz ~ -4.5 N + zmienny współczynnik tarcia na powierzchni XY
                double normalForce = -4.5 + 0.08 * Math.Sin(x * 0.15) * Math.Cos(y * 0.15);

                // Przestrzenna mapa chropowatości powierzchni (wyraźna strefa większego tarcia na środku)
                double zoneBoost = 0.18 * Math.Exp(-((x - 35.0) * (x - 35.0) + (y - 15.0) * (y - 15.0)) / 220.0);
                double muBase = 0.28 + zoneBoost + 0.03 * Math.Sin(x * 0.35 + y * 0.25);

                // Pik tarcia statycznego na starcie ruchu
                double staticPeak = (moving && moveElapsed < 0.25) ? 0.12 * Math.Exp(-moveElapsed * 14.0) : 0.0;
                double mu = muBase + staticPeak;

                double speed = Math.Sqrt(vx * vx + vy * vy);
                double ft = moving && speed > 0.05 ? Math.Abs(normalForce) * mu : 0.02;

                double dirX = speed > 0.05 ? -vx / speed : 0.0;
                double dirY = speed > 0.05 ? -vy / speed : 0.0;

                double noiseX = (rng.NextDouble() - 0.5) * 0.05;
                double noiseY = (rng.NextDouble() - 0.5) * 0.05;
                double noiseZ = (rng.NextDouble() - 0.5) * 0.04;

                double rawFx = ft * dirX + noiseX;
                double rawFy = ft * dirY + noiseY;
                double rawFz = normalForce + noiseZ;

                double fx, fy, fz;
                lock (_tareLock)
                {
                    _lastRawFx = rawFx;
                    _lastRawFy = rawFy;
                    _lastRawFz = rawFz;
                    if (_tareRequested)
                    {
                        _tareAccX += rawFx;
                        _tareAccY += rawFy;
                        _tareAccZ += rawFz;
                        _tareSamplesRemaining--;
                        if (_tareSamplesRemaining <= 0)
                        {
                            _zeroFx = _tareAccX / _tareSampleTotal;
                            _zeroFy = _tareAccY / _tareSampleTotal;
                            _zeroFz = _tareAccZ / _tareSampleTotal;
                            _tareRequested = false;
                            LogMessage?.Invoke("[GSV-4USB SIM] Tarowanie zakończone.");
                        }
                    }
                    fx = rawFx - _zeroFx;
                    fy = rawFy - _zeroFy;
                    fz = rawFz - _zeroFz;
                }

                var reading = new ForceReading
                {
                    Fx = fx,
                    Fy = fy,
                    Fz = fz,
                    Timestamp = DateTime.Now
                };

                Latest = reading;
                FramesReceived++;
                ReadingReceived?.Invoke(reading);

                Thread.Sleep((int)(dt * 1000));
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
