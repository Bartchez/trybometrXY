using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using TrybometrXY.Models;

namespace TrybometrXY.Services
{
    public sealed class DxfParseResult
    {
        public List<TrajectoryPoint> Points { get; init; } = new();
        public int EntityCount { get; init; }
        public double TotalLengthMm { get; init; }
        public double WidthMm { get; init; }
        public double HeightMm { get; init; }
        public string Summary { get; init; } = string.Empty;
    }

    /// <summary>
    /// Parser ASCII DXF (kompatybilny m.in. z Autodesk Inventor, AutoCAD, Fusion 360, LibreCAD).
    /// Obsługuje: LINE, LWPOLYLINE (wraz z łukami bulge), POLYLINE/VERTEX, ARC, CIRCLE oraz SPLINE (NURBS).
    /// Łączy oddzielne segmenty w ciągłą krzywą i dyskretyzuje je do zadanej rozdzielczości [mm].
    /// </summary>
    public static class DxfCurveParser
    {
        private readonly struct Pt
        {
            public double X { get; }
            public double Y { get; }
            public Pt(double x, double y) { X = x; Y = y; }
        }

        public static DxfParseResult ParseFile(string path, double stepResolutionMm = 0.5, bool shiftStartToOrigin = true)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Nie znaleziono pliku DXF.", path);

            stepResolutionMm = Math.Clamp(stepResolutionMm, 0.05, 50.0);

            var lines = File.ReadAllLines(path);
            var pairs = new List<(int code, string value)>(lines.Length / 2);
            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                if (int.TryParse(lines[i].Trim(), out int code))
                    pairs.Add((code, lines[i + 1].Trim()));
            }

            // Znajdź sekcję ENTITIES (jeśli jest)
            int idx = 0;
            bool inEntities = false;
            var chains = new List<List<Pt>>();
            int entityCount = 0;

            while (idx < pairs.Count)
            {
                var (code, val) = pairs[idx];
                if (code == 0 && val.Equals("SECTION", StringComparison.OrdinalIgnoreCase))
                {
                    if (idx + 1 < pairs.Count && pairs[idx + 1].code == 2 &&
                        pairs[idx + 1].value.Equals("ENTITIES", StringComparison.OrdinalIgnoreCase))
                    {
                        inEntities = true;
                        idx += 2;
                        continue;
                    }
                }
                if (inEntities && code == 0 && val.Equals("ENDSEC", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (!inEntities)
                {
                    idx++;
                    continue;
                }

                if (code == 0)
                {
                    string entityType = val.ToUpperInvariant();
                    idx++;
                    var entityData = new List<(int code, string value)>();
                    while (idx < pairs.Count && pairs[idx].code != 0)
                    {
                        entityData.Add(pairs[idx]);
                        idx++;
                    }

                    switch (entityType)
                    {
                        case "LINE":
                        {
                            var pts = ParseLine(entityData);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                        case "LWPOLYLINE":
                        {
                            var pts = ParseLwPolyline(entityData, stepResolutionMm);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                        case "POLYLINE":
                        {
                            var pts = ParseHeavyPolyline(entityData, pairs, ref idx, stepResolutionMm);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                        case "ARC":
                        {
                            var pts = ParseArc(entityData, stepResolutionMm);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                        case "CIRCLE":
                        {
                            var pts = ParseCircle(entityData, stepResolutionMm);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                        case "SPLINE":
                        {
                            var pts = ParseSpline(entityData, stepResolutionMm);
                            if (pts.Count >= 2) { chains.Add(pts); entityCount++; }
                            break;
                        }
                    }
                }
                else
                {
                    idx++;
                }
            }

            if (chains.Count == 0)
                throw new InvalidOperationException("Nie znaleziono żadnych krzywych (LINE, LWPOLYLINE, ARC, CIRCLE, SPLINE) w sekcji ENTITIES pliku DXF.");

            // Połącz rozbite segmenty w uporządkowaną krzywą (najbliższy koniec do końca)
            var merged = MergeChains(chains);

            // Dyskretyzuj długie odcinki proste do rozdzielczości stepResolutionMm
            var resampled = ResamplePolyline(merged, stepResolutionMm);

            if (resampled.Count < 2)
                throw new InvalidOperationException("Zaimportowana krzywa DXF ma zbyt małą długość.");

            // Opcjonalne przesunięcie punktu startowego do (0, 0)
            double offX = shiftStartToOrigin ? resampled[0].X : 0.0;
            double offY = shiftStartToOrigin ? resampled[0].Y : 0.0;

            var resultPoints = new List<TrajectoryPoint>(resampled.Count);
            double cumS = 0.0;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;

            for (int i = 0; i < resampled.Count; i++)
            {
                double x = resampled[i].X - offX;
                double y = resampled[i].Y - offY;
                if (i > 0)
                {
                    double dx = x - resultPoints[i - 1].X;
                    double dy = y - resultPoints[i - 1].Y;
                    cumS += Math.Sqrt(dx * dx + dy * dy);
                }
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                resultPoints.Add(new TrajectoryPoint
                {
                    X = x,
                    Y = y,
                    CumulativeS = cumS,
                    SegmentIndex = i
                });
            }

            double width = maxX - minX;
            double height = maxY - minY;

            return new DxfParseResult
            {
                Points = resultPoints,
                EntityCount = entityCount,
                TotalLengthMm = cumS,
                WidthMm = width,
                HeightMm = height,
                Summary = $"DXF: {entityCount} obiektów | {resultPoints.Count} pkt | Długość: {cumS:F2} mm | Zakres: {width:F1}×{height:F1} mm"
            };
        }

        private static double D(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;

        private static int I(string s) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

        private static List<Pt> ParseLine(List<(int code, string value)> data)
        {
            double x1 = 0, y1 = 0, x2 = 0, y2 = 0;
            foreach (var (c, v) in data)
            {
                switch (c)
                {
                    case 10: x1 = D(v); break;
                    case 20: y1 = D(v); break;
                    case 11: x2 = D(v); break;
                    case 21: y2 = D(v); break;
                }
            }
            return new List<Pt> { new(x1, y1), new(x2, y2) };
        }

        private static List<Pt> ParseLwPolyline(List<(int code, string value)> data, double stepMm)
        {
            var verts = new List<(double x, double y, double bulge)>();
            bool closed = false;
            bool hasX = false;
            double curX = 0, curY = 0, curBulge = 0;

            foreach (var (c, v) in data)
            {
                if (c == 70)
                {
                    closed = (I(v) & 1) != 0;
                }
                else if (c == 10)
                {
                    if (hasX)
                    {
                        verts.Add((curX, curY, curBulge));
                        curBulge = 0;
                    }
                    curX = D(v);
                    hasX = true;
                }
                else if (c == 20)
                {
                    curY = D(v);
                }
                else if (c == 42)
                {
                    curBulge = D(v);
                }
            }
            if (hasX) verts.Add((curX, curY, curBulge));

            return BuildPolylineWithBulge(verts, closed, stepMm);
        }

        private static List<Pt> ParseHeavyPolyline(
            List<(int code, string value)> headerData,
            List<(int code, string value)> allPairs,
            ref int idx,
            double stepMm)
        {
            bool closed = false;
            foreach (var (c, v) in headerData)
                if (c == 70) closed = (I(v) & 1) != 0;

            var verts = new List<(double x, double y, double bulge)>();

            while (idx < allPairs.Count)
            {
                if (allPairs[idx].code == 0)
                {
                    string subType = allPairs[idx].value.ToUpperInvariant();
                    idx++;
                    if (subType == "SEQEND")
                    {
                        while (idx < allPairs.Count && allPairs[idx].code != 0) idx++;
                        break;
                    }
                    if (subType == "VERTEX")
                    {
                        double x = 0, y = 0, b = 0;
                        while (idx < allPairs.Count && allPairs[idx].code != 0)
                        {
                            var (c, v) = allPairs[idx];
                            if (c == 10) x = D(v);
                            else if (c == 20) y = D(v);
                            else if (c == 42) b = D(v);
                            idx++;
                        }
                        verts.Add((x, y, b));
                        continue;
                    }
                    // Nieznany podtyp — wycofaj
                    idx--;
                    break;
                }
                idx++;
            }

            return BuildPolylineWithBulge(verts, closed, stepMm);
        }

        private static List<Pt> BuildPolylineWithBulge(List<(double x, double y, double bulge)> verts, bool closed, double stepMm)
        {
            var pts = new List<Pt>();
            if (verts.Count < 2) return pts;

            int segCount = closed ? verts.Count : verts.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                var v1 = verts[i];
                var v2 = verts[(i + 1) % verts.Count];

                if (i == 0) pts.Add(new Pt(v1.x, v1.y));

                if (Math.Abs(v1.bulge) < 1e-6)
                {
                    pts.Add(new Pt(v2.x, v2.y));
                }
                else
                {
                    // Łuk DXF z parametru bulge = tan(theta/4)
                    double dx = v2.x - v1.x;
                    double dy = v2.y - v1.y;
                    double chord = Math.Sqrt(dx * dx + dy * dy);
                    if (chord < 1e-9) continue;

                    double theta = 4.0 * Math.Atan(v1.bulge);
                    double radius = Math.Abs(chord / (2.0 * Math.Sin(theta / 2.0)));
                    double arcLen = Math.Abs(radius * theta);
                    int steps = Math.Max(4, (int)Math.Ceiling(arcLen / stepMm));

                    // Środek łuku
                    double halfChord = chord / 2.0;
                    double sagittaDist = halfChord / Math.Tan(theta / 2.0);
                    double midX = (v1.x + v2.x) / 2.0;
                    double midY = (v1.y + v2.y) / 2.0;
                    double nx = -dy / chord;
                    double ny = dx / chord;
                    double cx = midX + nx * sagittaDist;
                    double cy = midY + ny * sagittaDist;

                    double a1 = Math.Atan2(v1.y - cy, v1.x - cx);
                    for (int s = 1; s <= steps; s++)
                    {
                        double ang = a1 + theta * s / steps;
                        pts.Add(new Pt(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
                    }
                }
            }
            return pts;
        }

        private static List<Pt> ParseArc(List<(int code, string value)> data, double stepMm)
        {
            double cx = 0, cy = 0, r = 0, startDeg = 0, endDeg = 0;
            foreach (var (c, v) in data)
            {
                switch (c)
                {
                    case 10: cx = D(v); break;
                    case 20: cy = D(v); break;
                    case 40: r = D(v); break;
                    case 50: startDeg = D(v); break;
                    case 51: endDeg = D(v); break;
                }
            }
            if (r <= 1e-6) return new List<Pt>();

            double sweepDeg = endDeg - startDeg;
            while (sweepDeg <= 0) sweepDeg += 360.0;

            double arcLen = r * sweepDeg * Math.PI / 180.0;
            int steps = Math.Max(6, (int)Math.Ceiling(arcLen / stepMm));

            var pts = new List<Pt>(steps + 1);
            for (int i = 0; i <= steps; i++)
            {
                double rad = (startDeg + sweepDeg * i / steps) * Math.PI / 180.0;
                pts.Add(new Pt(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad)));
            }
            return pts;
        }

        private static List<Pt> ParseCircle(List<(int code, string value)> data, double stepMm)
        {
            double cx = 0, cy = 0, r = 0;
            foreach (var (c, v) in data)
            {
                switch (c)
                {
                    case 10: cx = D(v); break;
                    case 20: cy = D(v); break;
                    case 40: r = D(v); break;
                }
            }
            if (r <= 1e-6) return new List<Pt>();

            double circ = 2.0 * Math.PI * r;
            int steps = Math.Max(16, (int)Math.Ceiling(circ / stepMm));

            var pts = new List<Pt>(steps + 1);
            for (int i = 0; i <= steps; i++)
            {
                double rad = 2.0 * Math.PI * i / steps;
                pts.Add(new Pt(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad)));
            }
            return pts;
        }

        private static List<Pt> ParseSpline(List<(int code, string value)> data, double stepMm)
        {
            int degree = 3;
            var knots = new List<double>();
            var ctrlX = new List<double>();
            var ctrlY = new List<double>();
            var weights = new List<double>();
            var fitX = new List<double>();
            var fitY = new List<double>();

            foreach (var (c, v) in data)
            {
                switch (c)
                {
                    case 71: degree = I(v); break;
                    case 40: knots.Add(D(v)); break;
                    case 41: weights.Add(D(v)); break;
                    case 10: ctrlX.Add(D(v)); break;
                    case 20: ctrlY.Add(D(v)); break;
                    case 11: fitX.Add(D(v)); break;
                    case 21: fitY.Add(D(v)); break;
                }
            }

            int nCtrl = Math.Min(ctrlX.Count, ctrlY.Count);
            if (nCtrl >= degree + 1 && knots.Count >= nCtrl + degree + 1)
            {
                // Ewaluacja NURBS / B-Spline algorytmem Coxa-de Boora
                while (weights.Count < nCtrl) weights.Add(1.0);

                double approxLen = 0;
                for (int i = 1; i < nCtrl; i++)
                    approxLen += Dist(new Pt(ctrlX[i - 1], ctrlY[i - 1]), new Pt(ctrlX[i], ctrlY[i]));

                int samples = Math.Clamp((int)Math.Ceiling(approxLen / stepMm) * 2, 24, 2000);
                double uMin = knots[degree];
                double uMax = knots[nCtrl];
                if (uMax <= uMin) { uMin = knots.First(); uMax = knots.Last(); }

                var pts = new List<Pt>(samples + 1);
                for (int s = 0; s <= samples; s++)
                {
                    double u = uMin + (uMax - uMin) * s / samples;
                    if (s == samples) u = uMax - 1e-9;

                    double sumX = 0, sumY = 0, sumW = 0;
                    for (int i = 0; i < nCtrl; i++)
                    {
                        double b = BasisFunction(i, degree, u, knots);
                        if (b > 0)
                        {
                            double wb = b * weights[i];
                            sumX += wb * ctrlX[i];
                            sumY += wb * ctrlY[i];
                            sumW += wb;
                        }
                    }
                    if (sumW > 1e-12)
                        pts.Add(new Pt(sumX / sumW, sumY / sumW));
                }
                return pts;
            }

            // Fallback: fit points (jeśli SPLINE zapisał tylko punkty dopasowania)
            int nFit = Math.Min(fitX.Count, fitY.Count);
            if (nFit >= 2)
            {
                var pts = new List<Pt>(nFit);
                for (int i = 0; i < nFit; i++) pts.Add(new Pt(fitX[i], fitY[i]));
                return pts;
            }

            if (nCtrl >= 2)
            {
                var pts = new List<Pt>(nCtrl);
                for (int i = 0; i < nCtrl; i++) pts.Add(new Pt(ctrlX[i], ctrlY[i]));
                return pts;
            }

            return new List<Pt>();
        }

        private static double BasisFunction(int i, int p, double u, List<double> knots)
        {
            if (p == 0)
                return (u >= knots[i] && u < knots[i + 1]) ? 1.0 : 0.0;

            double denom1 = knots[i + p] - knots[i];
            double denom2 = knots[i + p + 1] - knots[i + 1];
            double term1 = denom1 > 1e-12 ? ((u - knots[i]) / denom1) * BasisFunction(i, p - 1, u, knots) : 0.0;
            double term2 = denom2 > 1e-12 ? ((knots[i + p + 1] - u) / denom2) * BasisFunction(i + 1, p - 1, u, knots) : 0.0;
            return term1 + term2;
        }

        private static List<Pt> MergeChains(List<List<Pt>> chains)
        {
            if (chains.Count == 1) return chains[0];

            var remaining = new List<List<Pt>>(chains);
            var ordered = new List<Pt>(remaining[0]);
            remaining.RemoveAt(0);

            while (remaining.Count > 0)
            {
                var tail = ordered[^1];
                int bestIdx = 0;
                bool reverseBest = false;
                double bestDist = double.MaxValue;

                for (int i = 0; i < remaining.Count; i++)
                {
                    var ch = remaining[i];
                    double dStart = Dist(tail, ch[0]);
                    double dEnd = Dist(tail, ch[^1]);
                    if (dStart < bestDist)
                    {
                        bestDist = dStart;
                        bestIdx = i;
                        reverseBest = false;
                    }
                    if (dEnd < bestDist)
                    {
                        bestDist = dEnd;
                        bestIdx = i;
                        reverseBest = true;
                    }
                }

                var next = remaining[bestIdx];
                remaining.RemoveAt(bestIdx);
                if (reverseBest) next.Reverse();

                int startFrom = (Dist(tail, next[0]) < 1e-3) ? 1 : 0;
                for (int k = startFrom; k < next.Count; k++)
                    ordered.Add(next[k]);
            }

            return ordered;
        }

        private static List<Pt> ResamplePolyline(List<Pt> raw, double maxStepMm)
        {
            var result = new List<Pt> { raw[0] };
            for (int i = 1; i < raw.Count; i++)
            {
                var p0 = raw[i - 1];
                var p1 = raw[i];
                double d = Dist(p0, p1);
                if (d < 1e-6) continue;

                if (d <= maxStepMm)
                {
                    result.Add(p1);
                }
                else
                {
                    int n = (int)Math.Ceiling(d / maxStepMm);
                    for (int s = 1; s <= n; s++)
                    {
                        double t = (double)s / n;
                        result.Add(new Pt(p0.X + (p1.X - p0.X) * t, p0.Y + (p1.Y - p0.Y) * t));
                    }
                }
            }
            return result;
        }

        private static double Dist(Pt a, Pt b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
