using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using TrybometrXY.Models;

namespace TrybometrXY.Controls
{
    /// <summary>
    /// Wykres 2: Trajektoria ruchu XY [mm] z zachowaniem proporcji 1:1.
    /// Pokazuje zadaną krzywą z pliku DXF (linia przerywana) oraz rzeczywisty tor odczytany z enkoderów (linia ciągła)
    /// wraz z aktualną pozycją głowicy.
    /// </summary>
    public sealed class TrajectoryXyChart : FrameworkElement
    {
        private IReadOnlyList<TrajectoryPoint> _targetPoints = Array.Empty<TrajectoryPoint>();
        private readonly List<(double x, double y)> _encoderPath = new();
        private double _liveX, _liveY;
        private bool _hasLive;

        public string Title { get; set; } = "Trajektoria ruchu XY: zadana (DXF) vs odczytana z enkoderów [mm]";

        private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(18, 22, 30));
        private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(42, 50, 66)), 1.0);
        private static readonly Pen AxisPen = new(new SolidColorBrush(Color.FromRgb(110, 125, 150)), 1.2);
        private static readonly Pen DxfPen = new(new SolidColorBrush(Color.FromRgb(80, 195, 255)), 1.8) { DashStyle = new DashStyle(new[] { 5.0, 4.0 }, 0) };
        private static readonly Pen EncPen = new(new SolidColorBrush(Color.FromRgb(74, 222, 128)), 2.2);
        private static readonly Brush StartBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        private static readonly Brush EndBrush = new SolidColorBrush(Color.FromRgb(251, 146, 60));
        private static readonly Brush LiveBrush = new SolidColorBrush(Color.FromRgb(250, 204, 21));
        private static readonly Pen LiveRingPen = new(new SolidColorBrush(Color.FromRgb(250, 204, 21)), 1.8);
        private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(185, 196, 215));
        private static readonly Brush TitleBrush = new SolidColorBrush(Color.FromRgb(235, 240, 248));
        private static readonly Typeface Font = new("Segoe UI");

        public void SetTargetTrajectory(IReadOnlyList<TrajectoryPoint> points)
        {
            _targetPoints = points ?? Array.Empty<TrajectoryPoint>();
            InvalidateVisual();
        }

        public void SetEncoderSamples(IReadOnlyList<MeasurementSample> samples)
        {
            _encoderPath.Clear();
            int step = Math.Max(1, samples.Count / 3000);
            for (int i = 0; i < samples.Count; i += step)
                _encoderPath.Add((samples[i].EncoderX, samples[i].EncoderY));
            InvalidateVisual();
        }

        public void SetLivePosition(double x, double y)
        {
            _liveX = x;
            _liveY = y;
            _hasLive = true;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 60 || h < 60) return;

            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            double left = 54, right = 18, top = 30, bottom = 32;
            double pw = Math.Max(10, w - left - right);
            double ph = Math.Max(10, h - top - bottom);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            dc.DrawText(MakeText(Title, 12.5, TitleBrush, FontWeights.SemiBold, dpi), new Point(left, 7));

            // Zakres z zachowaniem proporcji 1:1
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;

            foreach (var p in _targetPoints)
            {
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
            foreach (var p in _encoderPath)
            {
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.y > maxY) maxY = p.y;
            }
            if (_hasLive)
            {
                if (_liveX < minX) minX = _liveX;
                if (_liveX > maxX) maxX = _liveX;
                if (_liveY < minY) minY = _liveY;
                if (_liveY > maxY) maxY = _liveY;
            }

            if (minX == double.MaxValue)
            {
                minX = -10; maxX = 100;
                minY = -10; maxY = 60;
            }

            double spanX = Math.Max(10.0, maxX - minX);
            double spanY = Math.Max(10.0, maxY - minY);
            double pad = Math.Max(spanX, spanY) * 0.12;
            minX -= pad; maxX += pad;
            minY -= pad; maxY += pad;

            // Dopasowanie 1:1 do okna (aspect-ratio preserving)
            double cx = (minX + maxX) / 2.0;
            double cy = (minY + maxY) / 2.0;
            double scale = Math.Min(pw / (maxX - minX), ph / (maxY - minY));
            double halfWorldW = (pw / scale) / 2.0;
            double halfWorldH = (ph / scale) / 2.0;
            double viewMinX = cx - halfWorldW, viewMaxX = cx + halfWorldW;
            double viewMinY = cy - halfWorldH, viewMaxY = cy + halfWorldH;

            Point ToScreen(double x, double y) => new(
                left + (x - viewMinX) * scale,
                top + (viewMaxY - y) * scale);

            // Siatka
            int ticks = 5;
            for (int i = 0; i <= ticks; i++)
            {
                double f = (double)i / ticks;
                double vx = viewMinX + f * (viewMaxX - viewMinX);
                double px = left + f * pw;
                dc.DrawLine(GridPen, new Point(px, top), new Point(px, top + ph));
                var tx = MakeText($"{vx:F1}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(tx, new Point(px - tx.Width / 2, top + ph + 4));

                double vy = viewMaxY - f * (viewMaxY - viewMinY);
                double py = top + f * ph;
                dc.DrawLine(GridPen, new Point(left, py), new Point(left + pw, py));
                var ty = MakeText($"{vy:F1}", 10, LabelBrush, FontWeights.Normal, dpi);
                dc.DrawText(ty, new Point(left - ty.Width - 6, py - ty.Height / 2));
            }

            dc.DrawRectangle(null, AxisPen, new Rect(left, top, pw, ph));

            dc.PushClip(new RectangleGeometry(new Rect(left, top, pw, ph)));

            // 1. Krzywa zadana z DXF
            if (_targetPoints.Count >= 2)
            {
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    for (int i = 0; i < _targetPoints.Count; i++)
                    {
                        var pt = ToScreen(_targetPoints[i].X, _targetPoints[i].Y);
                        if (i == 0) ctx.BeginFigure(pt, false, false);
                        else ctx.LineTo(pt, true, false);
                    }
                }
                geom.Freeze();
                dc.DrawGeometry(null, DxfPen, geom);

                var pStart = ToScreen(_targetPoints[0].X, _targetPoints[0].Y);
                var pEnd = ToScreen(_targetPoints[^1].X, _targetPoints[^1].Y);
                dc.DrawEllipse(StartBrush, null, pStart, 4.5, 4.5);
                dc.DrawEllipse(EndBrush, null, pEnd, 4.5, 4.5);
            }

            // 2. Trajektoria rzeczywista z enkoderów
            if (_encoderPath.Count >= 2)
            {
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    for (int i = 0; i < _encoderPath.Count; i++)
                    {
                        var pt = ToScreen(_encoderPath[i].x, _encoderPath[i].y);
                        if (i == 0) ctx.BeginFigure(pt, false, false);
                        else ctx.LineTo(pt, true, false);
                    }
                }
                geom.Freeze();
                dc.DrawGeometry(null, EncPen, geom);
            }

            // 3. Aktualna pozycja głowicy
            if (_hasLive)
            {
                var pLive = ToScreen(_liveX, _liveY);
                dc.DrawEllipse(null, LiveRingPen, pLive, 7.5, 7.5);
                dc.DrawEllipse(LiveBrush, null, pLive, 3.0, 3.0);
                var coordTxt = MakeText($"({_liveX:F2}, {_liveY:F2}) mm", 10, LiveBrush, FontWeights.SemiBold, dpi);
                dc.DrawText(coordTxt, new Point(pLive.X + 10, pLive.Y - 14));
            }

            dc.Pop();

            // Podpisy osi i legenda
            var xLbl = MakeText("X [mm]", 10, LabelBrush, FontWeights.SemiBold, dpi);
            dc.DrawText(xLbl, new Point(left + pw - xLbl.Width, top + ph + 16));

            double lx = w - right - 4;
            DrawLegend(dc, ref lx, 8, "Enkoder", EncPen.Brush, dpi);
            DrawLegend(dc, ref lx, 8, "DXF zadane", DxfPen.Brush, dpi);
        }

        private static void DrawLegend(DrawingContext dc, ref double rightX, double y, string label, Brush color, double dpi)
        {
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
