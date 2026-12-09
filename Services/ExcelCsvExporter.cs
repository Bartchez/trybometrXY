using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TrybometrXY.Models;

namespace TrybometrXY.Services
{
    /// <summary>
    /// Eksport danych pomiarowych do formatu CSV (UTF-8 z BOM, separator średnik ';', przecinek dziesiętny),
    /// który otwiera się jednym dwuklikiem w polskim Excelu w gotowych kolumnach.
    /// Generuje także drugi plik z podsumowaniem statystycznym każdego cyklu (tarcie statyczne i kinetyczne).
    /// </summary>
    public static class ExcelCsvExporter
    {
        public static (string dataPath, string summaryPath) ExportForExcel(
            string filePath,
            IReadOnlyList<MeasurementSample> samples,
            string dxfFileName,
            double speedMmPerSec)
        {
            var pl = new CultureInfo("pl-PL");
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

            using (var sw = new StreamWriter(filePath, false, utf8Bom))
            {
                sw.WriteLine(
                    "Czas [s];Cykl;X_zadane [mm];Y_zadane [mm];X_enkoder [mm];Y_enkoder [mm];" +
                    "Droga_cyklu_s [mm];Droga_calkowita [mm];Predkosc [mm/s];Predkosc [m/s];" +
                    "Fx [N];Fy [N];Fz [N];Ft_tarcie_styczne [N];F_wypadkowa_3D [N];Wspolczynnik_tarcia_mu");

                foreach (var s in samples)
                {
                    sw.WriteLine(string.Join(";",
                        s.TimeSeconds.ToString("F4", pl),
                        s.Cycle.ToString(pl),
                        s.TargetX.ToString("F4", pl),
                        s.TargetY.ToString("F4", pl),
                        s.EncoderX.ToString("F4", pl),
                        s.EncoderY.ToString("F4", pl),
                        s.CycleDistanceMm.ToString("F4", pl),
                        s.PathDistanceMm.ToString("F4", pl),
                        s.SpeedMmPerSec.ToString("F3", pl),
                        (s.SpeedMmPerSec / 1000.0).ToString("F6", pl),
                        s.Fx.ToString("F4", pl),
                        s.Fy.ToString("F4", pl),
                        s.Fz.ToString("F4", pl),
                        s.Ft.ToString("F4", pl),
                        s.FMag.ToString("F4", pl),
                        s.FrictionCoeff.ToString("F4", pl)));
                }
            }

            // Plik podsumowania cykli
            string dir = Path.GetDirectoryName(filePath) ?? "";
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string summaryPath = Path.Combine(dir, $"{baseName}_podsumowanie.csv");

            using (var sw = new StreamWriter(summaryPath, false, utf8Bom))
            {
                sw.WriteLine($"Plik DXF;{dxfFileName}");
                sw.WriteLine($"Predkosc zadana [mm/s];{speedMmPerSec.ToString("F3", pl)}");
                sw.WriteLine($"Predkosc zadana [m/s];{(speedMmPerSec / 1000.0).ToString("F6", pl)}");
                sw.WriteLine($"Data eksportu;{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine();
                sw.WriteLine(
                    "Cykl;Liczba_probek;Dlugosc_drogi [mm];Ft_max [N];Ft_srednie [N];" +
                    "Fz_srednie [N];F_wypadkowa_max [N];Mu_statyczne_max;Mu_kinetyczne_srednie");

                foreach (var grp in samples.GroupBy(x => x.Cycle).OrderBy(g => g.Key))
                {
                    var list = grp.ToList();
                    if (list.Count == 0) continue;

                    double maxDist = list.Max(x => x.CycleDistanceMm);
                    double ftMax = list.Max(x => x.Ft);
                    double ftMean = list.Average(x => x.Ft);
                    double fzMean = list.Average(x => x.Fz);
                    double fMagMax = list.Max(x => x.FMag);

                    // Tarcie statyczne: maksimum mu w pierwszych 15% drogi (lub w całym cyklu)
                    var startZone = list.Where(x => x.CycleDistanceMm <= Math.Max(1.0, maxDist * 0.15)).ToList();
                    double muStatic = (startZone.Count > 0 ? startZone : list).Max(x => x.FrictionCoeff);

                    // Tarcie kinetyczne: średnie mu w środkowych 70% drogi (15%..85%)
                    var steadyZone = list.Where(x => x.CycleDistanceMm >= maxDist * 0.15 && x.CycleDistanceMm <= maxDist * 0.85).ToList();
                    double muKinetic = (steadyZone.Count > 0 ? steadyZone : list).Average(x => x.FrictionCoeff);

                    sw.WriteLine(string.Join(";",
                        grp.Key.ToString(pl),
                        list.Count.ToString(pl),
                        maxDist.ToString("F3", pl),
                        ftMax.ToString("F4", pl),
                        ftMean.ToString("F4", pl),
                        fzMean.ToString("F4", pl),
                        fMagMax.ToString("F4", pl),
                        muStatic.ToString("F4", pl),
                        muKinetic.ToString("F4", pl)));
                }
            }

            return (filePath, summaryPath);
        }
    }
}
