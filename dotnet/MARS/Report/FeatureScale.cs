// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// How a feature's values are laid out along the x axis of its QC figure.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace MARS.Report;

/// <summary>
/// Places a feature's values along an axis: linearly, or on a log scale when a linear axis
/// would crowd the data into one corner.
/// </summary>
/// <remarks>
/// <para>
/// Most of the space-charge features are ion counts and ratios of them. They span several
/// orders of magnitude with a long, thin upper tail, so on a linear axis bounded at the
/// 99.8th percentile nearly every row lands in the first few columns. On the reference
/// Stellar runs 80-94% of the rows of these features fell in the first 5 of 72 columns,
/// and the other 67 columns spent the figure drawing the tail.
/// </para>
/// <para>
/// The log axis is a plain <c>log10</c> of the positive values, ticked at decades. These
/// features are also exactly zero whenever there is no neighboring peak, and those rows are a
/// real and often large group that a log axis has no place for, so they are kept apart:
/// <see cref="HasZeros"/> says the figure should draw them as a column of their own beside
/// the axis.
/// </para>
/// </remarks>
internal sealed class FeatureScale
{
    /// <summary>Quantiles the axis is bounded at, so a few extreme rows do not set it.</summary>
    internal const double LowQuantile = 0.002;

    internal const double HighQuantile = 0.998;

    private FeatureScale(bool isLog, bool hasZeros, double low, double high)
    {
        IsLog = isLog;
        HasZeros = hasZeros;
        Low = low;
        High = high;
    }

    /// <summary>True when the axis is <c>log10</c> of the positive values, false when linear.</summary>
    public bool IsLog { get; }

    /// <summary>
    /// True on a log axis when some rows are exactly zero; they belong in a column of their own.
    /// </summary>
    public bool HasZeros { get; }

    /// <summary>Lower end of the axis, in axis units (after the transform).</summary>
    public double Low { get; }

    /// <summary>Upper end of the axis, in axis units (after the transform).</summary>
    public double High { get; }

    /// <summary>Chooses the scale for these values.</summary>
    /// <remarks>
    /// Log when the values are non-negative and 90% of them sit in the lowest 30% of a linear
    /// axis. That catches the counts and ratios, and leaves alone the features that already
    /// spread across their axis - m/z, the log intensities, time - including ones with a
    /// spike at one end, such as injection time pinned at its maximum, where a log would not
    /// help.
    /// </remarks>
    public static FeatureScale For(ReadOnlySpan<double> values)
    {
        double[] sample = Sample(values);
        double low = Quantile(sample, LowQuantile);
        double high = Quantile(sample, HighQuantile);
        var linear = new FeatureScale(false, false, low, high);

        if (!(low >= 0) || !(high > low)) return linear;
        if (Quantile(sample, 0.9) > low + (0.3 * (high - low))) return linear;

        // Zeros and negatives are judged on every value, not the sample. The sample is a
        // stride through the input, so a feature whose zeros fall between its picks - every
        // other row, say - would look zero-free, and its zero rows would map to NaN and drop
        // out of the figure instead of filling the zero column. A negative value has no place
        // on a log axis at all.
        bool hasZeros = false;
        foreach (double v in values)
        {
            if (v < 0) return linear;
            if (v == 0) hasZeros = true;
        }

        // The sample is sorted, so the positive values are its tail.
        int firstPositive = Array.FindIndex(sample, v => v > 0);
        if (firstPositive < 0 || sample.Length - firstPositive < 10) return linear;
        double[] positive = sample[firstPositive..];
        double positiveLow = Quantile(positive, LowQuantile);
        double positiveHigh = Quantile(positive, HighQuantile);
        if (!(positiveLow > 0) || !(positiveHigh > positiveLow)) return linear;

        return new FeatureScale(true, hasZeros, Math.Log10(positiveLow), Math.Log10(positiveHigh));
    }

    /// <summary>
    /// A value's position along the axis, or NaN if it has none - which on a log axis
    /// includes zero, drawn in its own column.
    /// </summary>
    public double Map(double value) => IsLog ? (value > 0 ? Math.Log10(value) : double.NaN) : value;

    /// <summary>The feature value at an axis position.</summary>
    public double Unmap(double position) => IsLog ? Math.Pow(10, position) : position;

    /// <summary>
    /// The values as axis positions. On a linear axis that is the input itself, so the
    /// common case costs no copy.
    /// </summary>
    public ReadOnlySpan<double> Positions(ReadOnlySpan<double> values)
    {
        if (!IsLog) return values;
        var result = new double[values.Length];
        for (int i = 0; i < values.Length; i++) result[i] = Map(values[i]);
        return result;
    }

    /// <summary>Tick marks as (axis position, label), spaced at least this many pixels apart.</summary>
    public IReadOnlyList<(double Position, string Label)> Ticks(double pixelWidth, double minimumGap = 30)
    {
        var axis = new Axis(Low, High, 0, pixelWidth);
        var ticks = new List<(double, string)>();

        if (!IsLog)
        {
            foreach (double tick in axis.Ticks(4)) ticks.Add((tick, axis.Format(tick)));
            return ticks;
        }

        // Powers of ten, filled in with 2 and 5 when the axis spans too few decades for the
        // powers alone to give a readable scale.
        int first = (int)Math.Floor(Low);
        int last = (int)Math.Ceiling(High);
        double[] steps = High - Low < 1.5 ? new[] { 1.0, 2, 5 } : new[] { 1.0 };
        double lastPixel = double.NegativeInfinity;
        for (int k = first; k <= last; k++)
        {
            foreach (double step in steps)
            {
                double value = step * Math.Pow(10, k);
                double position = Math.Log10(value);
                if (position < Low || position > High) continue;
                double pixel = axis.Map(position);
                if (pixel - lastPixel < minimumGap) continue;
                ticks.Add((position, FormatValue(value)));
                lastPixel = pixel;
            }
        }

        return ticks;
    }

    private static string FormatValue(double value)
    {
        if (value == 0) return "0";
        double magnitude = Math.Abs(value);
        if (magnitude >= 1e5 || magnitude < 1e-3)
        {
            return value.ToString("0.#e+0", CultureInfo.InvariantCulture);
        }

        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A deterministic, sorted subsample, for placing the axis without sorting millions of rows.
    /// </summary>
    private static double[] Sample(ReadOnlySpan<double> values)
    {
        const int cap = 20000;
        int stride = Math.Max(1, values.Length / cap);
        var sample = new List<double>(Math.Min(cap + 1, values.Length));
        for (int i = 0; i < values.Length; i += stride)
        {
            if (!double.IsNaN(values[i])) sample.Add(values[i]);
        }

        double[] sorted = sample.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    /// <summary>A quantile of an already sorted array.</summary>
    private static double Quantile(double[] sorted, double quantile)
    {
        if (sorted.Length == 0) return 0;
        int index = Math.Clamp((int)(quantile * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[index];
    }
}
