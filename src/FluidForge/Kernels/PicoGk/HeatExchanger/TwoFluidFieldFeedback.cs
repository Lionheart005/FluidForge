using System;
using System.Collections.Generic;
using System.Numerics;

namespace FluidForge.Kernels.PicoGk.HeatExchanger
{
    /// <summary>Local measurements that drive <see cref="FieldFeedbackRunner"/> (screening result, external 3D field, ...).</summary>
    public interface IFeedbackMeasurement
    {
        /// <summary>1 = hot, -1 = cold, 0 = solid/outside.</summary>
        int SampleLabel(Vector3 p);
        /// <summary>Speed [m/s] or a general flow indicator (&gt;= 0).</summary>
        float SampleSpeed(Vector3 p);
        /// <summary>Wall heat flux [W/m²] (&gt;= 0).</summary>
        float SampleHeatFlux(Vector3 p);
    }

    /// <summary>
    /// Generic regular-grid measurement (node-based, nearest-node sampling, x fastest). Outside the bounds the label is 0
    /// and speed / heat flux are 0. Adapters (e.g. for the O6 screening result) can simply build one of these.
    /// </summary>
    public sealed class GridFeedbackMeasurement : IFeedbackMeasurement
    {
        private readonly Vector3 _min, _max, _scale;
        private readonly int _nx, _ny, _nz;
        private readonly sbyte[] _labels;
        private readonly float[] _speeds, _flux;

        public GridFeedbackMeasurement(Vector3 min, Vector3 max, int nx, int ny, int nz, sbyte[] labels, float[] speeds, float[] heatFlux)
        {
            ArgumentNullException.ThrowIfNull(labels);
            ArgumentNullException.ThrowIfNull(speeds);
            ArgumentNullException.ThrowIfNull(heatFlux);
            if (nx < 1 || ny < 1 || nz < 1) throw new ArgumentOutOfRangeException(nameof(nx), "nx, ny, nz must be >= 1");
            int n = nx * ny * nz;
            if (labels.Length != n || speeds.Length != n || heatFlux.Length != n) throw new ArgumentException("Array lengths must equal nx*ny*nz.");
            Vector3 size = max - min;
            if (!(size.X >= 0f && size.Y >= 0f && size.Z >= 0f)) throw new ArgumentException("max must not be below min.");
            for (int i = 0; i < n; i++)
            {
                if (labels[i] < -1 || labels[i] > 1) throw new ArgumentException("labels must be -1, 0 or 1.", nameof(labels));
                if (!float.IsFinite(speeds[i]) || speeds[i] < 0f) throw new ArgumentException("speeds must be finite and >= 0.", nameof(speeds));
                if (!float.IsFinite(heatFlux[i]) || heatFlux[i] < 0f) throw new ArgumentException("heatFlux must be finite and >= 0.", nameof(heatFlux));
            }
            _min = min; _max = max; _nx = nx; _ny = ny; _nz = nz;
            _scale = new Vector3(
                size.X > 0f ? (nx - 1) / size.X : 0f,
                size.Y > 0f ? (ny - 1) / size.Y : 0f,
                size.Z > 0f ? (nz - 1) / size.Z : 0f);
            _labels = (sbyte[])labels.Clone();
            _speeds = (float[])speeds.Clone();
            _flux = (float[])heatFlux.Clone();
        }

        public static GridFeedbackMeasurement FromArrays(Vector3 min, Vector3 max, int nx, int ny, int nz, sbyte[] labels, float[] speeds, float[] heatFlux)
            => new(min, max, nx, ny, nz, labels, speeds, heatFlux);

        private int Index(Vector3 p)
        {
            if (p.X < _min.X || p.Y < _min.Y || p.Z < _min.Z || p.X > _max.X || p.Y > _max.Y || p.Z > _max.Z) return -1;
            Vector3 u = (p - _min) * _scale;
            int i = Math.Clamp((int)MathF.Round(u.X), 0, _nx - 1);
            int j = Math.Clamp((int)MathF.Round(u.Y), 0, _ny - 1);
            int k = Math.Clamp((int)MathF.Round(u.Z), 0, _nz - 1);
            return i + _nx * (j + _ny * k);
        }

        public int SampleLabel(Vector3 p) { int i = Index(p); return i < 0 ? 0 : _labels[i]; }
        public float SampleSpeed(Vector3 p) { int i = Index(p); return i < 0 ? 0f : _speeds[i]; }
        public float SampleHeatFlux(Vector3 p) { int i = Index(p); return i < 0 ? 0f : _flux[i]; }
    }

    /// <summary>Per-step reference values handed to the rule.</summary>
    public readonly record struct FeedbackContext(float ReferenceSpeed, float ReferenceHeatFlux, float StepSize, float MaxDeltaPerStep);

    /// <summary>Computes a signed bias delta Δφ at point p (&gt; 0 favours hot / narrows cold; &lt; 0 favours cold / narrows hot).</summary>
    public interface IFieldFeedbackRule
    {
        string RuleName { get; }
        float ComputeDelta(Vector3 p, IFeedbackMeasurement measurement, FeedbackContext context);
    }

    /// <summary>Narrows channels where a fluid rushes through fast but exchanges little heat (short circuit).</summary>
    public sealed class ShortCircuitNarrowingRule : IFieldFeedbackRule
    {
        public float HighSpeedRatio { get; init; } = 1.2f;
        public float LowFluxRatio { get; init; } = 0.8f;
        public string RuleName => "ShortCircuitNarrowing";

        public float ComputeDelta(Vector3 p, IFeedbackMeasurement measurement, FeedbackContext context)
        {
            int label = measurement.SampleLabel(p);
            if (label == 0) return 0f;
            float refSpeed = MathF.Max(context.ReferenceSpeed, 1e-12f);
            float speed = measurement.SampleSpeed(p);
            float flux = measurement.SampleHeatFlux(p);
            float excess = speed / refSpeed - HighSpeedRatio;
            if (!(excess > 0f) || !(flux < LowFluxRatio * context.ReferenceHeatFlux)) return 0f;
            float mag = context.StepSize * MathF.Tanh(excess);
            float d = label > 0 ? -mag : mag; // hot short circuit → push wall into hot (Δ<0); cold → Δ>0
            return Math.Clamp(d, -context.MaxDeltaPerStep, context.MaxDeltaPerStep);
        }
    }

    /// <summary>Widens under-flowed regions (choke upstream): hot → Δ&gt;0, cold → Δ&lt;0.</summary>
    public sealed class ChokeReliefRule : IFieldFeedbackRule
    {
        public float LowSpeedRatio { get; init; } = 0.5f;
        public string RuleName => "ChokeRelief";

        public float ComputeDelta(Vector3 p, IFeedbackMeasurement measurement, FeedbackContext context)
        {
            int label = measurement.SampleLabel(p);
            if (label == 0 || !(LowSpeedRatio > 0f)) return 0f;
            float refSpeed = MathF.Max(context.ReferenceSpeed, 1e-12f);
            float deficit = LowSpeedRatio - measurement.SampleSpeed(p) / refSpeed;
            if (!(deficit > 0f)) return 0f;
            float mag = context.StepSize * MathF.Tanh(2f * deficit / LowSpeedRatio);
            float d = label > 0 ? mag : -mag;
            return Math.Clamp(d, -context.MaxDeltaPerStep, context.MaxDeltaPerStep);
        }
    }

    public sealed class FieldFeedbackOptions
    {
        public int MaxSteps { get; init; } = 6;
        public float MinImprovement { get; init; } = 1e-3f;
        public float StepSize { get; init; } = 0.25f;
        public float MaxDeltaPerStep { get; init; } = 0.5f;
        public int LatticeNx { get; init; } = 12;
        public int LatticeNy { get; init; } = 12;
        public int LatticeNz { get; init; } = 12;
        public bool KeepHistory { get; init; } = true;

        /// <summary>
        /// Sub-samples per axis used to average the rule around each lattice node (deterministic raster at
        /// ±0.25·cell spacing; only points with label ≠ 0 are averaged, all solid → Δ = 0). 1 = single-point sampling.
        /// </summary>
        public int SubSamplesPerAxis { get; init; } = 3;

        /// <summary>
        /// When <c>true</c> the base field is gradient-normalised first
        /// (<c>TwoFluidOperators.BlendNormalized(base, base, 0)</c> ⇒ φ / max(|∇φ|, 0.05)), so φ approximates a signed
        /// distance and <see cref="StepSize"/> / <see cref="MaxDeltaPerStep"/> (and every Δ) act directly in <b>mm</b> of
        /// wall displacement. When <c>false</c> (default) Δ is in raw field units of the base field.
        /// </summary>
        public bool NormalizeBaseField { get; init; } = false;
    }

    /// <summary>JSON-friendly snapshot of one feedback step. <see cref="DeltaLatticeValues"/> is this step's Δ on the control lattice (x fastest).</summary>
    public sealed record FieldFeedbackStepRecord(int Step, double Score, float MaxAbsDelta, float MeanAbsDelta, float[] DeltaLatticeValues);

    public sealed record FieldFeedbackResult(
        ITwoFluidField FinalField,
        IReadOnlyList<FieldFeedbackStepRecord> History,
        bool Converged,
        string StopReason,
        int BestStep,
        double BestScore,
        float[] BestAccumulatedLatticeValues);

    public static class FieldFeedbackRunner
    {
        public const string StopConverged = "Converged";
        public const string StopNoImprovement = "NoImprovement";
        public const string StopMaxSteps = "MaxSteps";

        /// <summary>
        /// Iteratively biases <paramref name="initialField"/> by an accumulated <see cref="ControlLatticeField"/> of rule deltas.
        /// <paramref name="evaluateFn"/> scores a field (larger = better) and returns the measurement for the next rule pass.
        /// The best evaluated field is returned; a worse field is never returned.
        /// </summary>
        public static FieldFeedbackResult Run(
            ITwoFluidField initialField,
            Vector3 boundsMin,
            Vector3 boundsMax,
            IFieldFeedbackRule rule,
            Func<ITwoFluidField, (IFeedbackMeasurement Measurement, double Score)> evaluateFn,
            FieldFeedbackOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(initialField);
            ArgumentNullException.ThrowIfNull(rule);
            ArgumentNullException.ThrowIfNull(evaluateFn);
            options ??= new FieldFeedbackOptions();
            if (options.MaxSteps < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxSteps must be >= 1.");
            if (!(options.StepSize > 0f) || !(options.MaxDeltaPerStep > 0f)) throw new ArgumentOutOfRangeException(nameof(options), "StepSize and MaxDeltaPerStep must be > 0.");
            int nx = options.LatticeNx, ny = options.LatticeNy, nz = options.LatticeNz;
            if (nx < 2 || ny < 2 || nz < 2) throw new ArgumentOutOfRangeException(nameof(options), "Lattice sizes must be >= 2.");
            Vector3 size = boundsMax - boundsMin;
            if (!(size.X > 0f && size.Y > 0f && size.Z > 0f)) throw new ArgumentException("boundsMax must exceed boundsMin on every axis.");

            int n = nx * ny * nz;
            int sub = Math.Max(1, options.SubSamplesPerAxis);
            var nodes = new Vector3[n];
            Vector3 spacing = size / new Vector3(nx - 1, ny - 1, nz - 1);
            for (int k = 0; k < nz; k++)
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
                nodes[i + nx * (j + ny * k)] = boundsMin + spacing * new Vector3(i, j, k);

            // Deterministic sub-raster offsets at ±0.25·cell spacing (sub = 1 → node only).
            var offsets = new Vector3[sub * sub * sub];
            for (int c = 0, k = 0; k < sub; k++)
            for (int j = 0; j < sub; j++)
            for (int i = 0; i < sub; i++, c++)
            {
                Vector3 t = sub == 1 ? Vector3.Zero : new Vector3(i, j, k) / (sub - 1) * 2f - Vector3.One; // [-1, 1]
                offsets[c] = 0.25f * spacing * t;
            }

            ITwoFluidField baseField = options.NormalizeBaseField
                ? TwoFluidOperators.BlendNormalized(initialField, initialField, 0f)
                : initialField;

            var history = new List<FieldFeedbackStepRecord>();
            var accumulated = new float[n];
            float[] bestAccumulated = new float[n];
            float[]? lastDelta = null;
            bool halvingUsed = false;
            ITwoFluidField current = baseField, bestField = baseField;
            double bestScore = double.NegativeInfinity;
            int bestStep = -1;
            string stop = StopMaxSteps;

            for (int s = 0; s < options.MaxSteps; s++)
            {
                (IFeedbackMeasurement meas, double score) = evaluateFn(current);
                ArgumentNullException.ThrowIfNull(meas, "evaluateFn measurement");

                if (s > 0 && !(score > bestScore + options.MinImprovement))
                {
                    if (!halvingUsed && lastDelta != null && s + 1 < options.MaxSteps)
                    {
                        // Retry the same update once with half the step size, starting from the best state.
                        halvingUsed = true;
                        var half = new float[n];
                        float hMax = 0f; double hSum = 0;
                        for (int q = 0; q < n; q++)
                        {
                            half[q] = 0.5f * lastDelta[q];
                            accumulated[q] = bestAccumulated[q] + half[q];
                            float a = MathF.Abs(half[q]);
                            if (a > hMax) hMax = a;
                            hSum += a;
                        }
                        // Record: failed score; Δ is the halved retry update relative to the best lattice.
                        Add(history, options, new FieldFeedbackStepRecord(s, score, hMax, (float)(hSum / n), half));
                        lastDelta = half;
                        current = Build(baseField, accumulated, nx, ny, nz, boundsMin, boundsMax);
                        continue;
                    }
                    Add(history, options, new FieldFeedbackStepRecord(s, score, 0f, 0f, new float[n]));
                    stop = StopNoImprovement;
                    break;
                }
                bestScore = score; bestField = current; bestStep = s;
                bestAccumulated = (float[])accumulated.Clone();

                // Reference values over the fluid sub-samples.
                double sumSpeed = 0, sumFlux = 0; int fluid = 0;
                for (int q = 0; q < n; q++)
                foreach (Vector3 o in offsets)
                {
                    Vector3 p = nodes[q] + o;
                    if (meas.SampleLabel(p) == 0) continue;
                    sumSpeed += meas.SampleSpeed(p);
                    sumFlux += meas.SampleHeatFlux(p);
                    fluid++;
                }
                var ctx = new FeedbackContext(
                    fluid > 0 ? (float)(sumSpeed / fluid) : 0f,
                    fluid > 0 ? (float)(sumFlux / fluid) : 0f,
                    options.StepSize, options.MaxDeltaPerStep);

                var delta = new float[n];
                float maxAbs = 0f; double sumAbs = 0;
                for (int q = 0; q < n; q++)
                {
                    double acc = 0; int cnt = 0;
                    foreach (Vector3 o in offsets)
                    {
                        Vector3 p = nodes[q] + o;
                        if (meas.SampleLabel(p) == 0) continue;
                        float v = rule.ComputeDelta(p, meas, ctx);
                        acc += float.IsFinite(v) ? v : 0f;
                        cnt++;
                    }
                    float d = cnt > 0 ? (float)(acc / cnt) : 0f;
                    d = Math.Clamp(d, -options.MaxDeltaPerStep, options.MaxDeltaPerStep);
                    delta[q] = d;
                    float a = MathF.Abs(d);
                    if (a > maxAbs) maxAbs = a;
                    sumAbs += a;
                }
                Add(history, options, new FieldFeedbackStepRecord(s, score, maxAbs, (float)(sumAbs / n), delta));

                if (maxAbs <= 1e-9f) { stop = StopConverged; break; }

                lastDelta = delta;
                for (int q = 0; q < n; q++) accumulated[q] += delta[q];
                current = Build(baseField, accumulated, nx, ny, nz, boundsMin, boundsMax);
            }

            return new FieldFeedbackResult(bestField, history.AsReadOnly(), stop != StopMaxSteps, stop, bestStep, bestScore, bestAccumulated);
        }

        private static ITwoFluidField Build(ITwoFluidField baseField, float[] accumulated, int nx, int ny, int nz, Vector3 min, Vector3 max)
        {
            var lattice = new ControlLatticeField(accumulated, nx, ny, nz, min, max);
            return TwoFluidOperators.Bias(baseField, lattice.Evaluate);
        }

        private static void Add(List<FieldFeedbackStepRecord> history, FieldFeedbackOptions options, FieldFeedbackStepRecord record)
        {
            if (!options.KeepHistory) history.Clear();
            history.Add(record);
        }
    }
}
