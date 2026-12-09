using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using TrybometrXY.Models;

namespace TrybometrXY.Controls
{
    public enum ForceTrajectoryMode
    {
        /// <summary>Mapa cieplna siły wzdłuż rzeczywistej trajektorii XY z enkoderów (+ opcjonalne wektory siły)</summary>
        HeatmapXY,
        /// <summary>Wykres siły w funkcji drogi przebytej po krzywej F(s) z nakładaniem kolejnych cykli</summary>
        ForceVsDistance
    }

    public enum ForceMetric
    {
        Ft,    // Siła tarcia styczna sqrt(Fx^2 + Fy^2)
        Fx,
        Fy,
        Fz,
        FMag,  // Wypadkowa 3D
        Mu     // Współczynnik tarcia Ft / |Fz|
    }

    /// <summary>
    /// Wykres 3: Zależność siły od trajektorii enkoderów — dwa tryby analityczne:
    /// 1) Mapa cieplna siły na trajektorii XY (kolor = wartość siły / mu + wektory siły tarcia),
    /// 2) Siła w funkcji drogi wzdłuż krzywej F(s) z nakładaniem kolejnych powtórzeń (cykli).
    /// </summary>
    public sealed class ForceTrajectoryChart : FrameworkElement
    {
        private List<MeasurementSample> _samples = new();

        public ForceTrajectoryMode Mode { get; set; } = ForceTrajectoryMode.HeatmapXY;
        public ForceMetric Metric { get; set; } = ForceMetric.Ft;
        public bool ShowForceVectors { get; set; } = true;

        private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(18, 22, 30));
        private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(42, 50, 66)), 1.0);
        private static readonly Pen AxisPen = new(new SolidColorBrush(Color.FromRgb(110, 125, 150)), 1.2);
        private static readonly Pen VectorPen = new(new SolidColorBrush(Color.FromArgb(165, 255, 255, 255)), 1.1);
        private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(185, 196, 215));
        private static readonly Brush TitleBrush = new SolidColorBrush(Color.FromRgb(235, 240, 248));
        private static readonly Typeface Font = new("Segoe UI");

        private static readonly Color[] CycleColors =
        {
            Color.FromRgb(255, 206, 86),
            Color.FromRgb(56, 189, 248),
            Color.FromRgb(74, 222, 128),
            Color.FromRgb(244, 114, 182),
            Color.FromRgb(192, 132, 252),
            Color.FromRgb(251, 146, 60)
        };

        public void SetSamples(IReadOnlyList<MeasurementSample> samples)
        {
            _samples = new List<MeasurementSample>(samples);
            InvalidateVisual();
        }

        private double GetMetricValue(MeasurementSample s) => Metric switch
        {
            ForceMetric.Fx => s.Fx,
            ForceMetric.Fy => s.Fy,
            ForceMetric.Fz => s.Fz,
            ForceMetric.FMag => s.FMag,
            ForceMetric.Mu => s.FrictionCoeff,
            _ => s.Ft
        };

        private string MetricLabel => Metric switch
        {
            ForceMetric.Fx => "Fx [N]",
            ForceMetric.Fy => "Fy [N]",
            ForceMetric.Fz => "Fz [N]",
            ForceMetric.FMag => "|F| [N]",
            ForceMetric.Mu => "Wsp. tarcia μ [-]",
            _ => "Siła tarcia Ft [N]"
        };

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 80 || h < 80) return;

            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            if (Mode == ForceTrajectoryMode.HeatmapXY)
                RenderHeatmapXY(dc, w, h);
            else
                RenderForceVsDistance(dc, w, h);
        }

        private void RenderHeatmapXY(DrawingContext dc, double w, double h)
        {
            double left = 54, right = 72, top = 30, bottom = 32;
            double pw = Math.Max(10, w - left - right);
            double ph = Math.Max(10, h - top - bottom);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            string title = $"Mapa siły na trajektorii enkoderów XY — kolor: {MetricLabel}";
            dc.DrawText(MakeText(title, 12.5, TitleBrush, FontWeights.SemiBold, dpi), new Point(left, 7));

            if (_samples.Count < 2)
            {
                dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));
                var empty = MakeText("Uruchom test lub rejestrację, aby zobaczyć mapę siły wzdłuż trajektorii enkoderów.", 11.5, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(empty, new Point(left + (pw - empty.Width) / 2, top + (ph - empty.Height) / 2));
                return;
            }

            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;

            foreach (var s in _samples)
            {
                if (s.EncoderX < minX) minX = s.EncoderX;
                if (s.EncoderX > maxX) maxX = s.EncoderX;
                if (s.EncoderY < minY) minY = s.EncoderY;
                if (s.EncoderY > maxY) maxY = s.EncoderY;
                double v = GetMetricValue(s);
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }

            if (maxV - minV < 1e-4) { minV -= 0.1; maxV += 0.1; }

            double spanX = Math.Max(10.0, maxX - minX);
            double spanY = Math.Max(10.0, maxY - minY);
            double pad = Math.Max(spanX, spanY) * 0.14;
            minX -= pad; maxX += pad;
            minY -= pad; maxY += pad;

            double cx = (minX + maxX) / 2.0;
            double cy = (minY + maxY) / 2.0;
            double scale = Math.Min(pw / (maxX - minX), ph / (maxY - minY));
            double viewMinX = cx - (pw / scale) / 2.0, viewMaxX = cx + (pw / scale) / 2.0;
            double viewMinY = cy - (ph / scale) / 2.0, viewMaxY = cy + (ph / scale) / 2.0;

            Point ToScreen(double x, double y) => new(
                left + (x - viewMinX) * scale,
                top + (viewMaxY - y) * scale);

            // Siatka
            for (int i = 0; i <= 5; i++)
            {
                double f = i / 5.0;
                double px = left + f * pw;
                dc.DrawLine(GridPen, new Point(px, top), new Point(px, top + ph));
                var tx = MakeText($"{viewMinX + f * (viewMaxX - viewMinX):F1}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(tx, new Point(px - tx.Width / 2, top + ph + 4));

                double py = top + f * ph;
                dc.DrawLine(GridPen, new Point(left, py), new Point(left + pw, py));
                var ty = MakeText($"{viewMaxY - f * (viewMaxY - viewMinY):F1}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(ty, new Point(left - ty.Width - 6, py - ty.Height / 2));
            }
            dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));

            // Segmenty kolorowane wartością siły
            dc.PushClip(new RectangleGeometry(new Rect(left, top, pw, ph)));
            int step = Math.Max(1, _samples.Count / 2200);
            for (int i = step; i < _samples.Count; i += step)
            {
                var prev = _samples[i - step];
                var curr = _samples[i];
                if (prev.Cycle != curr.Cycle) continue;

                double v = 0.5 * (GetMetricValue(prev) + GetMetricValue(curr));
                double t = Math.Clamp((v - minV) / (maxV - minV), 0.0, 1.0);
                var pen = new Pen(new SolidColorBrush(TurboColor(t)), 4.0)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dc.DrawLine(pen, ToScreen(prev.EncoderX, prev.EncoderY), ToScreen(curr.EncoderX, curr.EncoderY));
            }

            // Opcjonalne wektory siły tarcia (Fx, Fy) wzdłuż trajektorii
            if (ShowForceVectors && _samples.Count >= 10)
            {
                int vecStep = Math.Max(1, _samples.Count / 36);
                double maxFt = Math.Max(0.1, _samples.Max(s => s.Ft));
                double maxArrowPx = Math.Min(pw, ph) * 0.075;

                for (int i = 0; i < _samples.Count; i += vecStep)
                {
                    var s = _samples[i];
                    if (s.Ft < maxFt * 0.05) continue;
                    var p0 = ToScreen(s.EncoderX, s.EncoderY);
                    double vx = (s.Fx / maxFt) * maxArrowPx;
                    double vy = -(s.Fy / maxFt) * maxArrowPx; // Y na ekranie w dół
                    var p1 = new Point(p0.X + vx, p0.Y + vy);
                    dc.DrawLine(VectorPen, p0, p1);
                    dc.DrawEllipse(Brushes.White, null, p1, 1.8, 1.8);
                }
            }
            dc.Pop();

            // Pasek skali kolorów (Colorbar) po prawej
            double cbX = left + pw + 12;
            double cbW = 14;
            int bands = 40;
            for (int i = 0; i < bands; i++)
            {
                double t = 1.0 - (double)i / (bands - 1);
                double y0 = top + (ph * i / bands);
                double y1 = top + (ph * (i + 1) / bands) + 0.5;
                dc.DrawRectangle(new SolidColorBrush(TurboColor(t)), null, new Rect(cbX, y0, cbW, y1 - y0));
            }
            dc.DrawRectangle(null, AxisPen, new Rect(cbX, top, cbW, ph));

            for (int i = 0; i <= 4; i++)
            {
                double f = i / 4.0;
                double val = maxV - f * (maxV - minV);
                double py = top + f * ph;
                var lbl = MakeText($"{val:F2}", 9.5, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(lbl, new Point(cbX + cbW + 5, py - lbl.Height / 2));
            }
        }

        private void RenderForceVsDistance(DrawingContext dc, double w, double h)
        {
            double left = 56, right = 18, top = 30, bottom = 32;
            double pw = Math.Max(10, w - left - right);
            double ph = Math.Max(10, h - top - bottom);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            string title = $"Zależność siły od przebytej drogi po krzywej: {MetricLabel} vs s [mm] (nakładanie cykli)";
            dc.DrawText(MakeText(title, 12.5, TitleBrush, FontWeights.SemiBold, dpi), new Point(left, 7));

            if (_samples.Count < 2)
            {
                dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));
                var empty = MakeText("Uruchom test wielocyklowy, aby porównać siłę tarcia w funkcji drogi s [mm].", 11.5, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(empty, new Point(left + (pw - empty.Width) / 2, top + (ph - empty.Height) / 2));
                return;
            }

            double sMin = 0;
            double sMax = Math.Max(1.0, _samples.Max(s => s.CycleDistanceMm));
            double yMin = _samples.Min(GetMetricValue);
            double yMax = _samples.Max(GetMetricValue);
            double pad = Math.Max(0.15, (yMax - yMin) * 0.12);
            yMin -= pad;
            yMax += pad;

            for (int i = 0; i <= 5; i++)
            {
                double f = i / 5.0;
                double py = top + f * ph;
                dc.DrawLine(GridPen, new Point(left, py), new Point(left + pw, py));
                var ty = MakeText($"{yMax - f * (yMax - yMin):F2}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(ty, new Point(left - ty.Width - 6, py - ty.Height / 2));

                double px = left + f * pw;
                dc.DrawLine(GridPen, new Point(px, top), new Point(px, top + ph));
                var tx = MakeText($"{sMin + f * (sMax - sMin):F1} mm", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(tx, new Point(px - tx.Width / 2, top + ph + 4));
            }
            dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));

            var byCycle = _samples.GroupBy(s => s.Cycle).OrderBy(g => g.Key).ToList();

            dc.PushClip(new RectangleGeometry(new Rect(left, top, pw, ph)));
            for (int cIdx = 0; cIdx < byCycle.Count; cIdx++)
            {
                var list = byCycle[cIdx].ToList();
                if (list.Count < 2) continue;

                var color = CycleColors[cIdx % CycleColors.Length];
                var pen = new Pen(new SolidColorBrush(color), 1.9);
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    int step = Math.Max(1, list.Count / 1500);
                    bool first = true;
                    for (int i = 0; i < list.Count; i += step)
                    {
                        var s = list[i];
                        double px = left + ((s.CycleDistanceMm - sMin) / (sMax - sMin)) * pw;
                        double py = top + ((yMax - GetMetricValue(s)) / (yMax - yMin)) * ph;
                        var pt = new Point(px, py);
                        if (first) { ctx.BeginFigure(pt, false, false); first = false; }
                        else ctx.LineTo(pt, true, false);
                    }
                }
                geom.Freeze();
                dc.DrawGeometry(null, pen, geom);
            }
            dc.Pop();

            // Legenda cykli
            double lx = w - right - 4;
            for (int cIdx = Math.Min(byCycle.Count, 6) - 1; cIdx >= 0; cIdx--)
            {
                var color = CycleColors[cIdx % CycleColors.Length];
                var txt = MakeText($"C{byCycle[cIdx].Key}", 10, LabelBrush, FontWeights.SemiBold, dpi);
                lx -= txt.Width;
                dc.DrawText(txt, new Point(lx, 8));
                lx -= 12;
                dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(lx, 12, 9, 5));
                lx -= 8;
            }
        }

        private static Color TurboColor(double t)
        {
            // Płynna naukowa paleta barw: niebieski -> cyjan -> zielony -> żółty -> czerwony
            t = Math.Clamp(t, 0.0, 1.0);
            byte r, g, b;
            if (t < 0.25)
            {
                double u = t / 0.25;
                r = (byte)(30 + 10 * u);
                g = (byte)(80 + 140 * u);
                b = (byte)(220 + 35 * u);
            }
            else if (t < 0.5)
            {
                double u = (t - 0.25) / 0.25;
                r = (byte)(40 + 40 * u);
                g = (byte)(220 + 20 * u);
                b = (byte)(255 - 165 * u);
            }
            else if (t < 0.75)
            {
                double u = (t - 0.5) / 0.25;
                r = (byte)(80 + 175 * u);
                g = (byte)(240 - 30 * u);
                b = (byte)(90 - 70 * u);
            }
            else
            {
                double u = (t - 0.75) / 0.25;
                r = 255;
                g = (byte)(210 - 165 * u);
                b = (byte)(20 + 30 * u);
            }
            return Color.FromRgb(r, g, b);
        }

        private static FormattedText MakeText(string s, double size, Brush brush, FontWeight weight, double dpi) =>
            new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Font.FontFamily, FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi);
    }
}
