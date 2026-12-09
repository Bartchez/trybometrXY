using System;

namespace TrybometrXY.Models
{
    public sealed class MeasurementSample
    {
        public double TimeSeconds { get; init; }
        public int Cycle { get; init; }
        public double TargetX { get; init; }
        public double TargetY { get; init; }
        public double EncoderX { get; init; }
        public double EncoderY { get; init; }
        public double PathDistanceMm { get; init; }
        public double CycleDistanceMm { get; init; }
        public double SpeedMmPerSec { get; init; }

        public double Fx { get; init; }
        public double Fy { get; init; }
        public double Fz { get; init; }

        /// <summary>Siła tarcia (styczna w płaszczyźnie XY): sqrt(Fx^2 + Fy^2)</summary>
        public double Ft => Math.Sqrt(Fx * Fx + Fy * Fy);

        /// <summary>Siła wypadkowa 3D: sqrt(Fx^2 + Fy^2 + Fz^2)</summary>
        public double FMag => Math.Sqrt(Fx * Fx + Fy * Fy + Fz * Fz);

        /// <summary>Współczynnik tarcia mu = Ft / |Fz| (0 jeśli |Fz| &lt; 0.05 N)</summary>
        public double FrictionCoeff => Math.Abs(Fz) >= 0.05 ? Ft / Math.Abs(Fz) : 0.0;
    }

    public sealed class TrajectoryPoint
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double CumulativeS { get; init; }
        public int SegmentIndex { get; init; }
    }

    public sealed class ForceReading
    {
        public double Fx { get; init; }
        public double Fy { get; init; }
        public double Fz { get; init; }
        public double F4 { get; init; }
        public ushort Raw1 { get; init; }
        public ushort Raw2 { get; init; }
        public ushort Raw3 { get; init; }
        public double Ft => Math.Sqrt(Fx * Fx + Fy * Fy);
        public double FMag => Math.Sqrt(Fx * Fx + Fy * Fy + Fz * Fz);
        public double Mu => Math.Abs(Fz) >= 0.05 ? Ft / Math.Abs(Fz) : 0.0;
        public DateTime Timestamp { get; init; } = DateTime.Now;
    }

    public sealed class MotionState
    {
        public double EncoderX { get; init; }
        public double EncoderY { get; init; }
        public double StepperX { get; init; }
        public double StepperY { get; init; }
        public bool IsMoving { get; init; }
        public bool LimitX { get; init; }
        public bool LimitY { get; init; }
        public DateTime Timestamp { get; init; } = DateTime.Now;
    }
}
