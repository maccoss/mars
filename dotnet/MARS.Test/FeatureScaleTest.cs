// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Linq;
using MARS.Report;
using Xunit;

namespace MARS.Test;

public sealed class FeatureScaleTest
{
    /// <summary>
    /// Ion counts as the space-charge features see them: log-normal across several decades,
    /// and exactly zero for a quarter of the rows, where there is no neighboring peak.
    /// </summary>
    private static double[] IonCounts(int rows = 20000)
    {
        var rng = new Random(3);
        var values = new double[rows];
        for (int i = 0; i < rows; i++)
        {
            double normal = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
            values[i] = i % 4 == 0 ? 0 : Math.Pow(10, 2 + (0.8 * normal));
        }

        return values;
    }

    [Fact]
    public void PutsLongTailedCountsOnALogAxis()
    {
        double[] values = IonCounts();
        FeatureScale scale = FeatureScale.For(values);

        Assert.True(scale.IsLog);

        // The zeros are a real group, not something to drop, but a log axis has no place for
        // them: they are flagged for a column of their own, and have no position on the axis.
        Assert.True(scale.HasZeros);
        Assert.True(double.IsNaN(scale.Map(0)));

        // The point of the log axis: the middle half of the positive values now spans a
        // useful part of it, where on a linear axis it filled a sliver at the left edge.
        double[] positive = values.Where(v => v > 0).OrderBy(v => v).ToArray();
        double q1 = scale.Map(positive[positive.Length / 4]);
        double q3 = scale.Map(positive[positive.Length * 3 / 4]);
        Assert.True((q3 - q1) / (scale.High - scale.Low) > 0.2);
    }

    [Fact]
    public void MapAndUnmapAreInverses()
    {
        FeatureScale scale = FeatureScale.For(IonCounts());
        foreach (double value in new[] { 0.5, 7, 120, 31000 })
        {
            Assert.Equal(value, scale.Unmap(scale.Map(value)), 6);
        }
    }

    [Fact]
    public void LabelsTicksInFeatureUnits()
    {
        FeatureScale scale = FeatureScale.For(IonCounts());
        var ticks = scale.Ticks(300);

        // A reader wants "100 ions", not the position on the transformed axis. Zero is not on
        // a log axis; the figure labels its own column.
        Assert.DoesNotContain(ticks, t => t.Label == "0");
        Assert.Contains(ticks, t => t.Label == "100");
        Assert.Contains(ticks, t => t.Label == "1000");
        Assert.All(ticks, t => Assert.InRange(t.Position, scale.Low, scale.High));

        var axis = new Axis(scale.Low, scale.High, 0, 300);
        for (int i = 1; i < ticks.Count; i++)
        {
            Assert.True(axis.Map(ticks[i].Position) - axis.Map(ticks[i - 1].Position) >= 30);
        }
    }

    [Fact]
    public void ALogFeatureWithoutZerosNeedsNoZeroColumn()
    {
        double[] values = IonCounts();
        for (int i = 0; i < values.Length; i += 4) values[i] = 50;

        FeatureScale scale = FeatureScale.For(values);
        Assert.True(scale.IsLog);
        Assert.False(scale.HasZeros);
    }

    /// <summary>
    /// Zeros that the sample's stride steps over are still zeros. With every other row zero
    /// across 40,000 rows the sample can be all positives; the zero column must not depend on
    /// that, or the zero rows would map to NaN and vanish from the figure.
    /// </summary>
    [Fact]
    public void ZerosTheSampleSkipsStillGetTheZeroColumn()
    {
        double[] counts = IonCounts(40000);
        double[] values = new double[counts.Length];
        for (int i = 0; i < values.Length; i++) values[i] = i % 2 == 1 ? 0 : Math.Max(counts[i], 1.0);

        FeatureScale scale = FeatureScale.For(values);
        Assert.True(scale.IsLog);
        Assert.True(scale.HasZeros);
    }

    [Fact]
    public void LeavesASpreadOutFeatureLinear()
    {
        // Fragment m/z: spread across its range, so a log axis would only distort it.
        var values = new double[10000];
        for (int i = 0; i < values.Length; i++) values[i] = 200 + (1000.0 * i / values.Length);

        FeatureScale scale = FeatureScale.For(values);

        Assert.False(scale.IsLog);
        Assert.Equal(300, scale.Map(300));
    }

    [Fact]
    public void LeavesAFeaturePinnedAtItsMaximumLinear()
    {
        // Injection time hitting its ceiling: the spike is at the top of the axis, and a log
        // axis, which spreads the bottom, would not help.
        var values = new double[10000];
        for (int i = 0; i < values.Length; i++) values[i] = i % 3 == 0 ? 0.0225 : 0.001 + (0.02 * i / values.Length);

        Assert.False(FeatureScale.For(values).IsLog);
    }

    [Fact]
    public void LeavesASignedFeatureLinear()
    {
        // The log axis is for magnitudes; a feature that goes negative has no zero to anchor it.
        double[] values = IonCounts();
        for (int i = 0; i < values.Length; i += 2) values[i] = -values[i];

        Assert.False(FeatureScale.For(values).IsLog);
    }

    [Fact]
    public void MarksALogAxisInTheFigure()
    {
        double[] feature = IonCounts(4000);
        var error = new double[feature.Length];
        for (int i = 0; i < error.Length; i++) error[i] = ((i % 41) - 20) * 0.005;

        string svg = Charts.FeatureVersusErrorPair(feature, error, error, "fragment ions", "Th");

        Assert.Contains("fragment ions (log scale)", svg, StringComparison.Ordinal);

        // The zero rows get their own column, labelled 0 and marked with their median.
        Assert.Contains(">0</text>", svg, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(svg, "<circle ").Count);
    }

    [Fact]
    public void BothPanelsShareOneCountScale()
    {
        // After correction the cloud is tighter, so its busiest cell holds more fragments;
        // the key has to cover that one, or the after panel saturates.
        var feature = new double[6000];
        var before = new double[feature.Length];
        var after = new double[feature.Length];
        for (int i = 0; i < feature.Length; i++)
        {
            feature[i] = 300 + (i % 600);
            before[i] = ((i % 97) - 48) * 0.004;
            after[i] = before[i] * 0.1;
        }

        string svg = Charts.FeatureVersusErrorPair(feature, before, after, "fragment m/z", "Th");

        Assert.Contains("fragments", svg, StringComparison.Ordinal);
        Assert.DoesNotContain("<circle ", svg, StringComparison.Ordinal);
        Assert.Contains("Before correction", svg, StringComparison.Ordinal);
        Assert.Contains("After correction", svg, StringComparison.Ordinal);
    }
}
