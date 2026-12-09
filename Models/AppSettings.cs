using System;
using System.IO;
using System.Text.Json;

namespace TrybometrXY.Models
{
    public sealed class AppSettings
    {
        // Porty COM
        public string GsvPort { get; set; } = "COM3";
        public int GsvBaudRate { get; set; } = 115200;
        public string EspPort { get; set; } = "COM4";
        public int EspBaudRate { get; set; } = 115200;

        // Kalibracja GSV-4USB (K3D35 10 N domyślnie)
        public double FullScaleFx { get; set; } = 10.0;
        public double FullScaleFy { get; set; } = 10.0;
        public double FullScaleFz { get; set; } = 10.0;
        public double OverloadLimitN { get; set; } = 9.0;
        public bool EnableOverloadStop { get; set; } = true;

        // Opcjonalna macierz kalibracyjna 3x3 (wierszowo: M00..M22)
        public bool UseCalibrationMatrix { get; set; } = false;
        public double[] Matrix3x3 { get; set; } = new double[]
        {
            1, 0, 0,
            0, 1, 0,
            0, 0, 1
        };

        // Kalibracja mechaniki (przeliczniki SI)
        public double StepsPerMmX { get; set; } = 320.0;   // np. 1/8 mikrokrok (1600 kr/obr) na śrubie skok 5 mm
        public double StepsPerMmY { get; set; } = 320.0;
        public double EncoderCountsPerMmX { get; set; } = 800.0; // np. 1000 P/R * 4 / 5 mm
        public double EncoderCountsPerMmY { get; set; } = 800.0;

        // Parametry ruchu
        public double SpeedMmPerSec { get; set; } = 10.0;
        public double ReturnSpeedMmPerSec { get; set; } = 25.0;
        public int RepeatCount { get; set; } = 3;
        public bool PingPongMode { get; set; } = false;
        public double DxfStepResolutionMm { get; set; } = 0.5;
        public bool ShiftDxfToOrigin { get; set; } = true;

        private static string SettingsPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "trybometr_settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                    if (loaded != null)
                    {
                        if (loaded.Matrix3x3 == null || loaded.Matrix3x3.Length != 9)
                            loaded.Matrix3x3 = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
                        return loaded;
                    }
                }
            }
            catch
            {
                // ignoruj błędny plik konfiguracyjny i użyj domyślnych
            }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsPath, json);
            }
            catch
            {
                // nie przerywaj pracy aplikacji przy błędzie zapisu ustawień
            }
        }
    }
}
