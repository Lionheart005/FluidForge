using System;
using System.Collections.Generic;
using System.Linq;

namespace FluidForge.Core
{
    /// <summary>
    /// Shared statistical helpers for solver convergence assessment (batch-mean trend tests,
    /// tail-mean standard uncertainty, and detrended oscillation amplitude).
    /// </summary>
    public static class ConvergenceStatistics
    {
        /// <summary>Number of batches for batch-mean statistics (trend test and uncertainty).</summary>
        public const int Batches = 8;

        /// <summary>
        /// Batch-mean statistics: splits the window into <see cref="Batches"/> equal-length batches and fits
        /// a line through batch means. <paramref name="significant"/> is true if the slope exceeds 3x its
        /// standard error (statistically significant drift). <paramref name="standardError"/> is the standard
        /// error of the window mean from batch scatter around the trend line.
        /// </summary>
        public static bool BatchStatistics(IReadOnlyList<float> values, out double standardError, out bool significant)
        {
            standardError = double.NaN;
            significant = false;
            if (values == null) return false;

            int size = values.Count / Batches;
            if (size < 2) return false;

            var means = new double[Batches];
            int offset = values.Count - size * Batches; // Drop leading remainder (startup)
            for (int b = 0; b < Batches; b++)
            {
                double sum = 0;
                for (int i = 0; i < size; i++) sum += values[offset + b * size + i];
                means[b] = sum / size;
            }

            double meanX = (Batches - 1) / 2.0, meanY = means.Average();
            double sxy = 0, sxx = 0;
            for (int b = 0; b < Batches; b++)
            {
                sxy += (b - meanX) * (means[b] - meanY);
                sxx += (b - meanX) * (b - meanX);
            }
            double slope = sxy / sxx;

            double ss = 0;
            for (int b = 0; b < Batches; b++)
            {
                double r = means[b] - (meanY + slope * (b - meanX));
                ss += r * r;
            }
            double residualSd = Math.Sqrt(ss / (Batches - 2));

            // Floor against division by zero on exact linear or constant histories
            double floor = 1e-9 * Math.Max(Math.Abs(meanY), 1e-12);
            double slopeError = Math.Max(residualSd, floor) / Math.Sqrt(sxx);

            significant = Math.Abs(slope) > 3.0 * slopeError && Math.Abs(slope) * (Batches - 1) > floor * 10;
            standardError = residualSd / Math.Sqrt(Batches);
            return true;
        }

        /// <summary>Peak-to-peak range of residuals from the least-squares trend line.</summary>
        public static float DetrendedPeakToPeak(IReadOnlyList<float> values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            int n = values.Count;
            if (n == 0) return 0f;

            double meanX = (n - 1) / 2.0;
            double meanY = 0;
            for (int i = 0; i < n; i++) meanY += values[i];
            meanY /= n;

            double sxy = 0, sxx = 0;
            for (int i = 0; i < n; i++)
            {
                sxy += (i - meanX) * (values[i] - meanY);
                sxx += (i - meanX) * (i - meanX);
            }
            double slope = sxx > 0 ? sxy / sxx : 0.0;

            double min = double.MaxValue, max = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                double residual = values[i] - (meanY + slope * (i - meanX));
                if (residual < min) min = residual;
                if (residual > max) max = residual;
            }
            return (float)(max - min);
        }

        /// <summary>
        /// Estimates the dominant oscillation period (in samples) of <paramref name="tail"/> using
        /// linear detrending and normalized autocorrelation (requiring a local maximum R(tau) &gt; 0.25
        /// strictly after the first zero-crossing or local trough, tau &gt;= 4, with mean-crossing fallback).
        /// Returns <c>0f</c> and <paramref name="completeCycles"/> = 0 for flat, non-periodic, or short (&lt; 16) series.
        /// </summary>
        public static float EstimateDominantPeriod(IReadOnlyList<float> tail, out int completeCycles)
        {
            completeCycles = 0;
            if (tail == null || tail.Count < 16)
                return 0f;

            int n = tail.Count;
            double meanX = (n - 1) / 2.0;
            double meanY = 0.0;
            for (int i = 0; i < n; i++)
            {
                if (!float.IsFinite(tail[i])) return 0f;
                meanY += tail[i];
            }
            meanY /= n;

            double sxy = 0.0, sxx = 0.0;
            for (int i = 0; i < n; i++)
            {
                double dx = i - meanX;
                sxy += dx * (tail[i] - meanY);
                sxx += dx * dx;
            }
            double slope = sxx > 0.0 ? sxy / sxx : 0.0;

            var detrended = new double[n];
            double varSum = 0.0;
            for (int i = 0; i < n; i++)
            {
                double r = tail[i] - (meanY + slope * (i - meanX));
                detrended[i] = r;
                varSum += r * r;
            }

            if (varSum / n < 1e-18)
                return 0f;

            int maxLag = n / 2;
            var acf = new double[maxLag + 1];
            acf[0] = 1.0;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double num = 0.0;
                double denA = 0.0;
                double denB = 0.0;
                int limit = n - lag;
                for (int i = 0; i < limit; i++)
                {
                    double a = detrended[i];
                    double b = detrended[i + lag];
                    num += a * b;
                    denA += a * a;
                    denB += b * b;
                }
                double denom = Math.Sqrt(denA * denB);
                acf[lag] = denom > 1e-18 ? num / denom : 0.0;
            }

            // Strictly skip the descending zero-lag main lobe: require passing a zero-crossing (R <= 0)
            // or a local trough before accepting a local maximum R(tau) > 0.25 at tau >= 4.
            bool passedZeroOrTrough = false;
            int bestLag = -1;
            for (int lag = 1; lag < maxLag; lag++)
            {
                if (!passedZeroOrTrough)
                {
                    if (acf[lag] <= 0.0 || (acf[lag] <= acf[lag - 1] && acf[lag] < acf[lag + 1]))
                        passedZeroOrTrough = true;
                    continue;
                }

                if (lag >= 4 && acf[lag] > 0.25 && acf[lag] > acf[lag - 1] && acf[lag] >= acf[lag + 1])
                {
                    bestLag = lag;
                    break;
                }
            }

            double period = 0.0;
            if (bestLag > 0)
            {
                period = bestLag;
                // Parabolic sub-sample peak interpolation
                if (bestLag > 1 && bestLag < maxLag)
                {
                    double y0 = acf[bestLag - 1], y1 = acf[bestLag], y2 = acf[bestLag + 1];
                    double denom = y0 - 2.0 * y1 + y2;
                    if (Math.Abs(denom) > 1e-12)
                    {
                        double delta = Math.Clamp(0.5 * (y0 - y2) / denom, -0.5, 0.5);
                        period = bestLag + delta;
                    }
                }
            }
            else
            {
                // Fallback: upward zero-crossing spacing of the detrended signal
                var crossings = new List<double>();
                for (int i = 1; i < n; i++)
                {
                    if (detrended[i - 1] <= 0.0 && detrended[i] > 0.0)
                    {
                        double frac = -detrended[i - 1] / Math.Max(detrended[i] - detrended[i - 1], 1e-18);
                        crossings.Add((i - 1) + frac);
                    }
                }

                if (crossings.Count >= 3)
                {
                    var intervals = new double[crossings.Count - 1];
                    for (int i = 0; i < intervals.Length; i++)
                        intervals[i] = crossings[i + 1] - crossings[i];
                    double meanP = intervals.Average();
                    double stdP = Math.Sqrt(intervals.Sum(v => (v - meanP) * (v - meanP)) / intervals.Length);
                    if (meanP >= 4.0 && stdP / Math.Max(meanP, 1e-12) < 0.5)
                        period = meanP;
                }
            }

            if (period <= 0.0 || !double.IsFinite(period))
                return 0f;

            completeCycles = (int)Math.Floor(n / period);
            return (float)period;
        }
    }
}
