using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using TrybometrXY.Models;

namespace TrybometrXY.Controls
{
    /// <summary>
    /// Wykres 1: Siła w 3 osiach (Fx, Fy, Fz) oraz siła tarcia (Ft) i wypadkowa (|F|) w funkcji czasu [s].
    /// </summary>
    public sealed class ForceTimeChart : FrameworkElement
    {
        private readonly List<(double t, double fx, double fy, double fz, double ft, double fmag)> _points = new();

        public bool ShowFx { get; set; } = true;
        public bool ShowFy { get; set; } = true;
        public bool ShowFz { get; set; } = true;
        public bool ShowFt { get; set; } = true;
        public bool ShowFMag { get; set; } = false;
        public string Title { get; set; } = "Siła w funkcji czasu F(t) [N]";

        private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(18, 22, 30));
        private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(42, 50, 66)), 1.0);
        private static readonly Pen ZeroPen = new(new SolidColorBrush(Color.FromRgb(95, 110, 135)), 1.2) { DashStyle = DashStyles.Dash };
        private static readonly Pen AxisPen = new(new SolidColorBrush(Color.FromRgb(110, 125, 150)), 1.2);
        private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(185, 196, 215));
        private static readonly Brush TitleBrush = new SolidColorBrush(Color.FromRgb(235, 240, 248));

        private static readonly Pen PenFx = new(new SolidColorBrush(Color.FromRgb(255, 99, 132)), 1.7);
        private static readonly Pen PenFy = new(new SolidColorBrush(Color.FromRgb(75, 192, 192)), 1.7);
        private static readonly Pen PenFz = new(new SolidColorBrush(Color.FromRgb(99, 164, 255)), 1.7);
        private static readonly Pen PenFt = new(new SolidColorBrush(Color.FromRgb(255, 206, 86)), 2.2);
        private static readonly Pen PenFMag = new(new SolidColorBrush(Color.FromRgb(199, 125, 255)), 1.6);

        private static readonly Typeface Font = new("Segoe UI");

        public void SetData(IReadOnlyList<MeasurementSample> samples)
        {
            _points.Clear();
            // Decymacja jeśli próbek > 2500 dla płynnego 60 FPS
            int step = Math.Max(1, samples.Count / 2500);
            for (int i = 0; i < samples.Count; i += step)
            {
                var s = samples[i];
                _points.Add((s.TimeSeconds, s.Fx, s.Fy, s.Fz, s.Ft, s.FMag));
            }
            InvalidateVisual();
        }

        public void SetLiveBuffer(IReadOnlyList<(double t, ForceReading f)> liveBuffer)
        {
            _points.Clear();
            for (int i = 0; i < liveBuffer.Count; i++)
            {
                var (t, f) = liveBuffer[i];
                _points.Add((t, f.Fx, f.Fy, f.Fz, f.Ft, f.FMag));
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 60 || h < 60) return;

            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            double left = 56, right = 18, top = 30, bottom = 32;
            double pw = Math.Max(10, w - left - right);
            double ph = Math.Max(10, h - top - bottom);

            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // Tytuł
            dc.DrawText(MakeText(Title, 12.5, TitleBrush, FontWeights.SemiBold, dpi), new Point(left, 7));

            // Zakres danych
            double tMin = 0, tMax = 10;
            double yMin = -2, yMax = 2;

            if (_points.Count >= 2)
            {
                tMin = _points[0].t;
                tMax = _points[^1].t;
                if (tMax - tMin < 0.5) tMax = tMin + 0.5;

                yMin = double.MaxValue;
                yMax = double.MinValue;
                foreach (var p in _points)
                {
                    if (ShowFx) { yMin = Math.Min(yMin, p.fx); yMax = Math.Max(yMax, p.fx); }
                    if (ShowFy) { yMin = Math.Min(yMin, p.fy); yMax = Math.Max(yMax, p.fy); }
                    if (ShowFz) { yMin = Math.Min(yMin, p.fz); yMax = Math.Max(yMax, p.fz); }
                    if (ShowFt) { yMin = Math.Min(yMin, p.ft); yMax = Math.Max(yMax, p.ft); }
                    if (ShowFMag) { yMin = Math.Min(yMin, p.fmag); yMax = Math.Max(yMax, p.fmag); }
                }
                if (yMin == double.MaxValue) { yMin = -1; yMax = 1; }
                double pad = Math.Max(0.25, (yMax - yMin) * 0.12);
                yMin -= pad;
                yMax += pad;
            }

            // Siatka Y
            int yTicks = 5;
            for (int i = 0; i <= yTicks; i++)
            {
                double frac = (double)i / yTicks;
                double val = yMax - frac * (yMax - yMin);
                double py = top + frac * ph;
                dc.DrawLine(GridPen, new Point(left, py), new Point(left + pw, py));
                var txt = MakeText($"{val:F2}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(txt, new Point(left - txt.Width - 6, py - txt.Height / 2));
            }

            // Siatka X
            int xTicks = 6;
            for (int i = 0; i <= xTicks; i++)
            {
                double frac = (double)i / xTicks;
                double val = tMin + frac * (tMax - tMin);
                double px = left + frac * pw;
                dc.DrawLine(GridPen, new Point(px, top), new Point(px, top + ph));
                var txt = MakeText($"{val:F1}s", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(txt, new Point(px - txt.Width / 2, top + ph + 4));
            }

            // Linia zera Y=0
            if (yMin < 0 && yMax > 0)
            {
                double py0 = top + (yMax / (yMax - yMin)) * ph;
                dc.DrawLine(ZeroPen, new Point(left, py0), new Point(left + pw, py0));
            }

            // Ramka wykresu
            dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));

            // Serie danych
            if (_points.Count >= 2)
            {
                dc.PushClip(new RectangleGeometry(new Rect(left, top, pw, ph)));
                if (ShowFz) DrawSeries(dc, p => p.fz, PenFz, left, top, pw, ph, tMin, tMax, yMin, yMax);
                if (ShowFx) DrawSeries(dc, p => p.fx, PenFx, left, top, pw, ph, tMin, tMax, yMin, yMax);
                if (ShowFy) DrawSeries(dc, p => p.fy, PenFy, left, top, pw, ph, tMin, tMax, yMin, yMax);
                if (ShowFMag) DrawSeries(dc, p => p.fmag, PenFMag, left, top, pw, ph, tMin, tMax, yMin, yMax);
                if (ShowFt) DrawSeries(dc, p => p.ft, PenFt, left, top, pw, ph, tMin, tMax, yMin, yMax);
                dc.Pop();
            }
            else
            {
                var empty = MakeText("Oczekiwanie na dane z czujnika siły...", 11.5, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(empty, new Point(left + (pw - empty.Width) / 2, top + (ph - empty.Height) / 2));
            }

            // Legenda (prawy górny róg)
            double lx = w - right - 4;
            DrawLegendItem(dc, ref lx, 8, "Ft", PenFt.Brush, ShowFt, dpi);
            DrawLegendItem(dc, ref lx, 8, "|F|", PenFMag.Brush, ShowFMag, dpi);
            DrawLegendItem(dc, ref lx, 8, "Fz", PenFz.Brush, ShowFz, dpi);
            DrawLegendItem(dc, ref lx, 8, "Fy", PenFy.Brush, ShowFy, dpi);
            DrawLegendItem(dc, ref lx, 8, "Fx", PenFx.Brush, ShowFx, dpi);
        }

        private void DrawSeries(
            DrawingContext dc,
            Func<(double t, double fx, double fy, double fz, double ft, double fmag), double> selector,
            Pen pen, double left, double top, double pw, double ph,
            double tMin, double tMax, double yMin, double yMax)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                for (int i = 0; i < _points.Count; i++)
                {
                    var p = _points[i];
                    double px = left + ((p.t - tMin) / (tMax - tMin)) * pw;
                    double py = top + ((yMax - selector(p)) / (yMax - yMin)) * ph;
                    var pt = new Point(px, py);
                    if (i == 0) ctx.BeginFigure(pt, false, false);
                    else ctx.LineTo(pt, true, false);
                }
            }
            geom.Freeze();
            dc.DrawGeometry(null, pen, geom);
        }

        private static void DrawLegendItem(DrawingContext dc, ref double rightX, double y, string label, Brush color, bool active, double dpi)
        {
            if (!active) return;
            var txt = MakeText(label, 10.5, LabelBrush, FontWeights.SemiBold, dpi);
            rightX -= txt.Width;
            dc.DrawText(txt, new Point(rightX, y));
            rightX -= 14;
            dc.DrawRectangle(color, null, new Rect(rightX, y + 4, 10, 6));
            rightX -= 10;
        }

        private static FormattedText MakeText(string s, double size, Brush brush, FontWeight weight, double dpi) =>
            new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Font.FontFamily, FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi);
    }
}
