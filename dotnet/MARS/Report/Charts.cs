// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// The chart types the QC report uses.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace MARS.Report;

/// <summary>Chart rendering for the QC report. Every method returns a standalone SVG.</summary>
public static class Charts
{
    private const int Width = 760;
    private const int Height = 340;
    private const int Left = 66;
    private const int Right = 18;
    private const int Top = 34;
    private const int Bottom = 46;

    private const string Grid = "var(--grid)";
    private const string Axis0 = "var(--axis)";
    private const string Muted = "var(--muted)";
    private const string Before = "#d2695a";
    private const string After = "#3f7fbf";

    /// <summary>
    /// Histogram of the mass error before and after correction, overlaid.
    ///
    /// This is the headline figure: if the after distribution is not visibly narrower than
    /// the before one, nothing else in the report matters.
    /// </summary>
    public static string ErrorHistogram(
        ReadOnlySpan<double> before, ReadOnlySpan<double> after, string unit, int bins = 160)
    {
        var svg = new Svg(Width, Height);
        if (before.Length == 0) return Empty(svg, "No matched fragments.");

        // A few extreme rows should not squash the informative part of the axis into a
        // sliver, so bound the range at a high percentile of the uncorrected error.
        double limit = SymmetricLimit(before, 0.995);
        var x = new Axis(-limit, limit, Left, Width - Right);

        int[] beforeCounts = Bin(before, -limit, limit, bins);
        int[] afterCounts = after.Length > 0 ? Bin(after, -limit, limit, bins) : Array.Empty<int>();

        int peak = 0;
        foreach (int c in beforeCounts) peak = Math.Max(peak, c);
        foreach (int c in afterCounts) peak = Math.Max(peak, c);
        var y = new Axis(0, peak <= 0 ? 1 : peak, Top, Height - Bottom, invert: true);

        Frame(svg, x, y, $"mass error ({unit})", "fragments");

        DrawBars(svg, beforeCounts, x, y, -limit, limit, Before, 0.55);
        if (afterCounts.Length > 0) DrawBars(svg, afterCounts, x, y, -limit, limit, After, 0.55);

        // Zero is the whole point of the figure; make it unmissable.
        double zero = x.Map(0);
        svg.Line(zero, Top, zero, Height - Bottom, Axis0, 1, "3 3");

        Legend(svg, after.Length > 0);
        return svg.ToString();
    }

    /// <summary>
    /// Median mass error over retention time and fragment m/z, before and after correction,
    /// side by side on a shared color scale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Side by side sharing one scale is the point: the question is whether the structure in
    /// the left panel is gone from the right, and two panels scaled independently cannot
    /// answer it - a faint residue would be stretched to look like the original.
    /// </para>
    /// <para>
    /// The scale comes from the cell medians actually drawn, not from the raw per-row error.
    /// A cell median over hundreds of rows is far tighter than the rows it averages, so
    /// scaling it against the raw spread washes the field out to near-white, which is
    /// exactly what an earlier version of this chart did.
    /// </para>
    /// </remarks>
    public static string ErrorHeatmapPair(
        ReadOnlySpan<double> retentionTime, ReadOnlySpan<double> fragmentMz,
        ReadOnlySpan<double> before, ReadOnlySpan<double> after, string unit,
        int xBins = 44, int yBins = 36, int minimumPerCell = 8)
    {
        const int height = 400;
        var svg = new Svg(Width, height);
        if (before.Length == 0) return Empty(svg, "No matched fragments.");

        bool paired = after.Length == before.Length;
        (double rtMin, double rtMax) = Range(retentionTime);
        (double mzMin, double mzMax) = Range(fragmentMz);

        double?[] beforeCells = CellMedians(
            retentionTime, fragmentMz, before, rtMin, rtMax, mzMin, mzMax, xBins, yBins, minimumPerCell);
        double?[]? afterCells = paired
            ? CellMedians(retentionTime, fragmentMz, after, rtMin, rtMax, mzMin, mzMax, xBins, yBins, minimumPerCell)
            : null;

        // One scale for both panels, taken from the uncorrected field so the corrected one is
        // measured against it rather than against itself.
        double scale = CellScale(beforeCells);

        const int top = 46;
        const int bottom = 64;
        const int gap = 24;
        const int barWidth = 52;
        int panelWidth = paired
            ? (Width - Left - Right - gap - barWidth) / 2
            : Width - Left - Right - barWidth;
        int panelHeight = height - top - bottom;

        DrawPanel(svg, beforeCells, xBins, yBins, scale, Left, top, panelWidth, panelHeight,
            rtMin, rtMax, mzMin, mzMax, paired ? "Before correction" : "As measured", showY: true);

        if (paired)
        {
            DrawPanel(svg, afterCells!, xBins, yBins, scale, Left + panelWidth + gap, top,
                panelWidth, panelHeight, rtMin, rtMax, mzMin, mzMax, "After correction", showY: false);
        }

        VerticalColorBar(svg, Width - Right - barWidth + 10, top, panelHeight, scale, unit);
        svg.Text(13, top + (panelHeight / 2.0), "fragment m/z", anchor: "middle", size: 15, rotate: -90);
        return svg.ToString();
    }

    /// <summary>Median of each cell, or null where too few rows landed in it.</summary>
    /// <remarks>
    /// A cell holding one or two rows has a median that is just those rows, so coloring it
    /// scatters saturated noise across the field and hides the structure. Requiring a
    /// handful leaves thin regions blank instead, which is honest.
    /// </remarks>
    private static double?[] CellMedians(
        ReadOnlySpan<double> xValues, ReadOnlySpan<double> yValues, ReadOnlySpan<double> value,
        double xLow, double xHigh, double yLow, double yHigh, int xBins, int yBins, int minimum)
    {
        var cells = new List<double>[xBins * yBins];
        for (int i = 0; i < value.Length; i++)
        {
            int cx = Bucket(xValues[i], xLow, xHigh, xBins);
            int cy = Bucket(yValues[i], yLow, yHigh, yBins);
            if (cx < 0 || cy < 0) continue;
            int index = (cy * xBins) + cx;
            (cells[index] ??= new List<double>()).Add(value[i]);
        }

        var medians = new double?[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            List<double>? rows = cells[i];
            if (rows is null || rows.Count < minimum) continue;
            rows.Sort();
            medians[i] = rows[rows.Count / 2];
        }

        return medians;
    }

    private static double CellScale(double?[] cells)
    {
        var magnitudes = new List<double>();
        foreach (double? cell in cells)
        {
            if (cell is double v) magnitudes.Add(Math.Abs(v));
        }

        if (magnitudes.Count == 0) return 1;
        magnitudes.Sort();

        // The 97th percentile of what is drawn. Lower than this and the ramp saturates on
        // ordinary cells, so the cell-to-cell noise in a median reads as structure; much
        // higher and the field washes out again.
        double limit = magnitudes[Math.Min(magnitudes.Count - 1, (int)(magnitudes.Count * 0.97))];
        return limit > 0 ? limit : 1;
    }

    private static void DrawPanel(
        Svg svg, double?[] cells, int xBins, int yBins, double scale,
        double left, double top, double width, double height,
        double rtMin, double rtMax, double mzMin, double mzMax, string title, bool showY)
    {
        var pixels = new byte[xBins * yBins * 3];
        FillBackground(pixels);
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i] is not double median) continue;
            int cy = i / xBins, cx = i % xBins;
            SetPixel(pixels, xBins, cx, yBins - 1 - cy, Diverging(median, scale));
        }

        svg.Image(left, top, width, height, Png.DataUri(pixels, xBins, yBins));
        svg.Rect(left, top, width, 1, Axis0);
        svg.Rect(left, top + height, width, 1, Axis0);
        svg.Rect(left, top, 1, height, Axis0);
        svg.Rect(left + width, top, 1, height, Axis0);
        svg.Text(left + (width / 2), top - 12, title, anchor: "middle", size: 16, bold: true);

        var x = new Axis(rtMin, rtMax, left, left + width);
        foreach (double tick in x.Ticks(5))
        {
            double px = x.Map(tick);
            svg.Line(px, top + height, px, top + height + 4, Axis0, 1);
            svg.Text(px, top + height + 16, x.Format(tick), anchor: "middle", size: 13, fill: Muted);
        }

        svg.Text(left + (width / 2), top + height + 34, "retention time (min)", anchor: "middle", size: 15);

        if (!showY) return;
        var y = new Axis(mzMin, mzMax, top, top + height, invert: true);
        foreach (double tick in y.Ticks(5))
        {
            double py = y.Map(tick);
            svg.Line(left - 4, py, left, py, Axis0, 1);
            svg.Text(left - 7, py + 3.5, y.Format(tick), anchor: "end", size: 13, fill: Muted);
        }
    }

    private static void VerticalColorBar(
        Svg svg, double x, double top, double height, double scale, string unit)
    {
        const int steps = 48;
        double band = height / steps;
        for (int i = 0; i < steps; i++)
        {
            double t = 1 - (2.0 * i / (steps - 1));
            svg.Rect(x, top + (i * band), 13, band + 0.6, ColorOf(Diverging(t * scale, scale)));
        }

        svg.Rect(x, top, 13, 1, Axis0);
        svg.Rect(x, top + height, 13, 1, Axis0);

        string limit = scale.ToString(scale < 0.01 ? "0.####" : "0.###", CultureInfo.InvariantCulture);
        svg.Text(x + 16, top + 8, "+" + limit, size: 10, fill: Muted);
        svg.Text(x + 16, top + (height / 2) + 3, "0", size: 10, fill: Muted);
        svg.Text(x + 16, top + height, "-" + limit, size: 10, fill: Muted);
        svg.Text(x + 16, top + height + 15, unit, size: 10, fill: Muted);
    }

    private static string ColorOf((byte R, byte G, byte B) c) =>
        "rgb(" + c.R.ToString(CultureInfo.InvariantCulture) + "," +
        c.G.ToString(CultureInfo.InvariantCulture) + "," +
        c.B.ToString(CultureInfo.InvariantCulture) + ")";

    /// <summary>
    /// Mass error against one feature as a density, before and after correction, side by
    /// side.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Colored on a square-root scale over the whole panel, on the viridis ramp, with empty
    /// cells left white. The square root lifts the sparse cells enough to show the shape of
    /// the cloud without letting them compete with its core, and one scale for the whole
    /// panel keeps the color meaning a number of fragments, read off the bar beside the
    /// panels. Both panels share that scale, so the after panel being visibly tighter is the
    /// result. Viridis is perceptually near-uniform and rises monotonically in lightness, so
    /// it survives being printed in grayscale.
    /// </para>
    /// <para>
    /// Features that would crowd into one corner of a linear axis are drawn on a log axis,
    /// with the rows that are exactly zero as a column of their own beside it; see
    /// <see cref="FeatureScale"/>.
    /// </para>
    /// </remarks>
    public static string FeatureVersusErrorPair(
        ReadOnlySpan<double> feature, ReadOnlySpan<double> before, ReadOnlySpan<double> after,
        string featureName, string unit, int xBins = 72, int yBins = 56)
    {
        const int height = 400;
        var svg = new Svg(Width, height);
        if (feature.Length == 0) return Empty(svg, "No matched fragments.");

        bool paired = after.Length == before.Length;
        FeatureScale scale = FeatureScale.For(feature);
        ReadOnlySpan<double> position = scale.Positions(feature);

        // One vertical range for both panels: the after panel being visibly tighter is the
        // result, and rescaling it away would hide exactly that.
        double limit = SymmetricLimit(before, 0.99);

        const int top = 46;
        const int bottom = 64;
        const int gap = 24;
        const int barWidth = 74;
        int panelWidth = paired
            ? (Width - Left - Right - gap - barWidth) / 2
            : Width - Left - Right - barWidth;
        int panelHeight = height - top - bottom;

        DensityGrid gridBefore = DensityGrid.Of(feature, position, before, scale, limit, xBins, yBins);
        DensityGrid? gridAfter = paired
            ? DensityGrid.Of(feature, position, after, scale, limit, xBins, yBins)
            : null;
        int peak = Math.Max(gridBefore.Peak, gridAfter?.Peak ?? 0);

        string axisLabel = scale.IsLog ? featureName + " (log scale)" : featureName;

        DrawDensityPanel(
            svg, gridBefore, peak, position, before, scale, limit,
            Left, top, panelWidth, panelHeight, paired ? "Before correction" : "As measured",
            axisLabel, showY: true, unit: unit);

        if (gridAfter is not null)
        {
            DrawDensityPanel(
                svg, gridAfter, peak, position, after, scale, limit,
                Left + panelWidth + gap, top, panelWidth, panelHeight, "After correction",
                axisLabel, showY: false, unit: unit);
        }

        CountBar(svg, Width - Right - barWidth + 14, top, panelHeight, peak);
        return svg.ToString();
    }

    /// <summary>Exponent for the density color ramp: 0.5 is a square-root scale.</summary>
    private const double DensityGamma = 0.5;

    /// <summary>
    /// Fewest fragments a column needs before its median is drawn, and the zero column
    /// before its median dot is.
    /// </summary>
    /// <remarks>
    /// A median through a column of a dozen rows is noise, and a trend line drawn through
    /// noise reads as signal.
    /// </remarks>
    internal const int MinimumColumnRows = 100;

    /// <summary>Width in pixels of the zero column, and of the gap between it and the axis.</summary>
    private const int ZeroColumnWidth = 10;

    private const int ZeroColumnGap = 10;

    /// <summary>Fragment counts per cell of one density panel.</summary>
    private sealed class DensityGrid
    {
        private DensityGrid(int xBins, int yBins)
        {
            XBins = xBins;
            YBins = yBins;
            Counts = new int[xBins * yBins];
            ZeroCounts = new int[yBins];
            ColumnRows = new int[xBins];
        }

        public int XBins { get; }

        public int YBins { get; }

        /// <summary>Row-major counts, <c>[y * XBins + x]</c>, y rising with the error.</summary>
        public int[] Counts { get; }

        /// <summary>Counts for the rows whose feature is exactly zero, on a log axis.</summary>
        public int[] ZeroCounts { get; }

        public int[] ColumnRows { get; }

        /// <summary>The errors of the zero rows, for their median.</summary>
        public List<double> ZeroErrors { get; } = new();

        /// <summary>The busiest cell of the main area; the zero column is not counted.</summary>
        /// <remarks>
        /// A feature can be zero for a third of the rows, and every one of them lands in the
        /// one column, so letting that column set the scale would wash out the rest. It is
        /// scaled on its own instead.
        /// </remarks>
        public int Peak { get; private set; }

        public static DensityGrid Of(
            ReadOnlySpan<double> feature, ReadOnlySpan<double> position, ReadOnlySpan<double> error,
            FeatureScale scale, double limit, int xBins, int yBins)
        {
            var grid = new DensityGrid(xBins, yBins);
            for (int i = 0; i < position.Length; i++)
            {
                int cy = Bucket(error[i], -limit, limit, yBins);
                if (scale.HasZeros && feature[i] == 0)
                {
                    grid.ZeroErrors.Add(error[i]);
                    if (cy >= 0) grid.ZeroCounts[cy]++;
                    continue;
                }

                int cx = Bucket(position[i], scale.Low, scale.High, xBins);
                if (cx < 0) continue;
                grid.ColumnRows[cx]++;
                if (cy >= 0) grid.Counts[(cy * xBins) + cx]++;
            }

            foreach (int count in grid.Counts) grid.Peak = Math.Max(grid.Peak, count);
            return grid;
        }
    }

    /// <summary>Draws one density panel: the cells, the median line, the axes.</summary>
    private static void DrawDensityPanel(
        Svg svg, DensityGrid grid, int peak,
        ReadOnlySpan<double> position, ReadOnlySpan<double> error,
        FeatureScale scale, double limit,
        double left, double top, double width, double height,
        string title, string axisLabel, bool showY, string unit)
    {
        int xBins = grid.XBins, yBins = grid.YBins;
        double mainLeft = scale.HasZeros ? left + ZeroColumnWidth + ZeroColumnGap : left;
        double mainWidth = left + width - mainLeft;
        double scaleFor = Math.Max(1, peak);

        var pixels = new byte[xBins * yBins * 3];
        for (int cy = 0; cy < yBins; cy++)
        {
            for (int cx = 0; cx < xBins; cx++)
            {
                SetPixel(pixels, xBins, cx, yBins - 1 - cy, DensityColor(grid.Counts[(cy * xBins) + cx], scaleFor));
            }
        }

        svg.Image(mainLeft, top, mainWidth, height, Png.DataUri(pixels, xBins, yBins));
        Outline(svg, mainLeft, top, mainWidth, height);

        var y = new Axis(-limit, limit, top, top + height, invert: true);
        var x = new Axis(scale.Low, scale.High, mainLeft, mainLeft + mainWidth);

        if (scale.HasZeros)
        {
            // Scaled to its own busiest cell: every zero row lands in this one column, so on
            // the panel's scale it would be solid dark whenever zeros are common, and its
            // shape - the part worth seeing - would be lost.
            int zeroPeak = 1;
            foreach (int count in grid.ZeroCounts) zeroPeak = Math.Max(zeroPeak, count);

            var column = new byte[yBins * 3];
            for (int cy = 0; cy < yBins; cy++)
            {
                SetPixel(column, 1, 0, yBins - 1 - cy, DensityColor(grid.ZeroCounts[cy], zeroPeak));
            }

            svg.Image(left, top, ZeroColumnWidth, height, Png.DataUri(column, 1, yBins));
            Outline(svg, left, top, ZeroColumnWidth, height);
            svg.Line(left, y.Map(0), left + ZeroColumnWidth, y.Map(0), Axis0, 1, "3 3");
            svg.Line(left + (ZeroColumnWidth / 2.0), top + height, left + (ZeroColumnWidth / 2.0), top + height + 4, Axis0, 1);
            svg.Text(left + (ZeroColumnWidth / 2.0), top + height + 16, "0", anchor: "middle", size: 13, fill: Muted);

            if (grid.ZeroErrors.Count >= MinimumColumnRows)
            {
                grid.ZeroErrors.Sort();
                double median = grid.ZeroErrors[grid.ZeroErrors.Count / 2];
                svg.Circle(left + (ZeroColumnWidth / 2.0), y.Map(Math.Clamp(median, -limit, limit)), 3.4,
                    "#1a1d21", "stroke=\"#ffffff\" stroke-width=\"1.2\"");
            }
        }

        svg.Text(left + (width / 2), top - 12, title, anchor: "middle", size: 16, bold: true);

        svg.Line(mainLeft, y.Map(0), mainLeft + mainWidth, y.Map(0), Axis0, 1, "4 3");
        MedianTrend(svg, position, error, grid.ColumnRows, x, y, scale.Low, scale.High, xBins);

        foreach ((double tick, string label) in scale.Ticks(mainWidth))
        {
            double px = x.Map(tick);
            svg.Line(px, top + height, px, top + height + 4, Axis0, 1);
            svg.Text(px, top + height + 16, label, anchor: "middle", size: 13, fill: Muted);
        }

        svg.Text(left + (width / 2), top + height + 34, axisLabel, anchor: "middle", size: 15);

        if (showY)
        {
            foreach (double tick in y.Ticks(5))
            {
                double py = y.Map(tick);
                svg.Line(left - 4, py, left, py, Axis0, 1);
                svg.Text(left - 7, py + 4, y.Format(tick), anchor: "end", size: 13, fill: Muted);
            }

            svg.Text(13, top + (height / 2), $"mass error ({unit})", anchor: "middle", size: 15, rotate: -90);
        }
    }

    private static void Outline(Svg svg, double left, double top, double width, double height)
    {
        svg.Rect(left, top, width, 1, Axis0);
        svg.Rect(left, top + height, width, 1, Axis0);
        svg.Rect(left, top, 1, height, Axis0);
        svg.Rect(left + width, top, 1, height, Axis0);
    }

    /// <summary>
    /// Median error per column, drawn over the density.
    /// </summary>
    /// <remarks>
    /// Cased - a dark stroke under a white one - so it reads over both the white of an empty
    /// cell and the dark core of the cloud. Broken over columns with too few rows for a
    /// median to mean anything, rather than bridged across them.
    /// </remarks>
    private static void MedianTrend(
        Svg svg, ReadOnlySpan<double> position, ReadOnlySpan<double> error, int[] columnRows,
        Axis x, Axis y, double low, double high, int bins)
    {
        var buckets = new List<double>[bins];
        for (int i = 0; i < position.Length; i++)
        {
            int b = Bucket(position[i], low, high, bins);
            if (b < 0 || columnRows[b] < MinimumColumnRows) continue;
            (buckets[b] ??= new List<double>()).Add(error[i]);
        }

        var points = new List<(double X, double Y)>();
        double step = (high - low) / bins;
        for (int b = 0; b <= bins; b++)
        {
            List<double>? values = b < bins ? buckets[b] : null;
            if (values is null || values.Count == 0)
            {
                DrawCased(svg, points);
                points.Clear();
                continue;
            }

            values.Sort();
            points.Add((x.Map(low + ((b + 0.5) * step)), y.Map(values[values.Count / 2])));
        }
    }

    private static void DrawCased(Svg svg, List<(double X, double Y)> points)
    {
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points);
        svg.Polyline(span, "#1a1d21", 3.4);
        svg.Polyline(span, "#ffffff", 1.6);
    }

    /// <summary>
    /// A cell's color: white when empty, otherwise viridis at the square root of its share of
    /// the busiest cell.
    /// </summary>
    private static (byte R, byte G, byte B) DensityColor(int count, double peak) =>
        count <= 0 ? ((byte)255, (byte)255, (byte)255) : Viridis(Math.Min(1, Math.Pow(count / peak, DensityGamma)));

    /// <summary>
    /// The color key, against fragment counts on the same square-root spacing the cells use.
    /// </summary>
    private static void CountBar(Svg svg, double x, double top, double height, int peak)
    {
        const int steps = 64;
        const int barWidth = 13;
        double band = height / steps;
        for (int i = 0; i < steps; i++)
        {
            double t = 1 - ((double)i / (steps - 1));
            svg.Rect(x, top + (i * band), barWidth, band + 0.6, ColorOf(Viridis(t)));
        }

        Outline(svg, x, top, barWidth, height);

        int max = Math.Max(1, peak);
        var counts = new Axis(0, max, 0, 1);
        foreach (double tick in counts.Ticks(4))
        {
            if (tick < 0 || tick > max) continue;
            double py = top + height - (height * Math.Sqrt(tick / max));
            svg.Line(x + barWidth, py, x + barWidth + 3, py, Axis0, 1);
            svg.Text(x + barWidth + 5, py + 4, tick.ToString("N0", CultureInfo.InvariantCulture), size: 11, fill: Muted);
        }

        svg.Text(x, top + height + 16, "fragments", size: 11, fill: Muted);
        svg.Text(x, top + height + 29, "per cell", size: 11, fill: Muted);
    }

    /// <summary>
    /// The viridis ramp, interpolated between its usual anchors.
    /// </summary>
    /// <remarks>
    /// Chosen for the reason it is usually chosen: it is perceptually near-uniform, so equal
    /// steps in density look like equal steps in color, and it rises monotonically in
    /// lightness so it survives being printed in grayscale.
    /// </remarks>
    private static (byte R, byte G, byte B) Viridis(double t)
    {
        (double R, double G, double B)[] anchors =
        {
            (68, 1, 84), (72, 40, 120), (62, 74, 137), (49, 104, 142), (38, 130, 142),
            (31, 158, 137), (53, 183, 121), (109, 205, 89), (180, 222, 44), (253, 231, 37),
        };

        double clamped = Math.Clamp(t, 0, 1) * (anchors.Length - 1);
        int i = Math.Min((int)clamped, anchors.Length - 2);
        double f = clamped - i;

        return (
            (byte)Math.Round(anchors[i].R + ((anchors[i + 1].R - anchors[i].R) * f)),
            (byte)Math.Round(anchors[i].G + ((anchors[i + 1].G - anchors[i].G) * f)),
            (byte)Math.Round(anchors[i].B + ((anchors[i + 1].B - anchors[i].B) * f)));
    }

    /// <summary>
    /// Each fold's accuracy against the pooled figure, with a band at one standard
    /// deviation either side of the fold mean.
    /// </summary>
    /// <remarks>
    /// The variance is the point of plotting this at all. A single held-out number says how
    /// the model did on one split; the picture says whether that number was luck. Folds
    /// sitting almost on top of each other mean the estimate is stable and the headline
    /// figure can be quoted as-is. Folds scattered across the band mean the cohort contains
    /// regions the model handles very differently, and the pooled number is an average over
    /// them rather than a description of any of them.
    /// </remarks>
    public static string FoldSpread(
        IReadOnlyList<double> perFold, double pooled, double spread, string unit, string metric)
    {
        const int height = 215;
        var svg = new Svg(Width, height);
        if (perFold.Count == 0) return Empty(svg, "No folds to show.");

        double lowest = pooled, highest = pooled;
        foreach (double value in perFold)
        {
            lowest = Math.Min(lowest, value);
            highest = Math.Max(highest, value);
        }

        // Pad by the spread so the band is visible even when the folds are nearly identical,
        // which is the common and desirable case.
        double pad = Math.Max(double.IsNaN(spread) ? 0 : spread * 2, (highest - lowest) * 0.6);
        if (pad <= 0) pad = Math.Abs(pooled) * 0.02;
        if (pad <= 0) pad = 1;

        var x = new Axis(lowest - pad, highest + pad, Left, Width - Right);
        double axisY = height - 54;
        double dotY = axisY - 46;

        if (!double.IsNaN(spread) && spread > 0)
        {
            double mean = 0;
            foreach (double value in perFold) mean += value;
            mean /= perFold.Count;

            double bandLow = x.Map(mean - spread);
            double bandHigh = x.Map(mean + spread);
            svg.Rect(bandLow, dotY - 22, bandHigh - bandLow, 44, After,
                "fill-opacity=\"0.12\"");
            svg.Text((bandLow + bandHigh) / 2, dotY - 28, "+/- 1 sd", anchor: "middle",
                size: 10, fill: Muted);
        }

        double pooledX = x.Map(pooled);
        svg.Line(pooledX, dotY - 26, pooledX, dotY + 26, Before, 2);
        svg.Text(pooledX, dotY + 40, "pooled " + pooled.ToString("0.0000", CultureInfo.InvariantCulture),
            anchor: "middle", size: 10, fill: Before);

        for (int i = 0; i < perFold.Count; i++)
        {
            double px = x.Map(perFold[i]);
            // Spread the dots vertically so folds with near-identical values stay countable
            // rather than drawing on top of one another.
            double py = dotY - 14 + (i * (28.0 / Math.Max(1, perFold.Count - 1)));
            svg.Rect(px - 3, py - 3, 6, 6, After);
            svg.Text(px + 7, py + 3.5, (i + 1).ToString(CultureInfo.InvariantCulture), size: 9, fill: Muted);
        }

        foreach (double tick in x.Ticks(6))
        {
            double px = x.Map(tick);
            svg.Line(px, axisY, px, axisY + 4, Axis0, 1);
            svg.Text(px, axisY + 18, x.Format(tick), anchor: "middle", size: 13, fill: Muted);
        }

        svg.Line(Left, axisY, Width - Right, axisY, Axis0, 1);
        svg.Text(Left, 22, $"{metric} per fold ({unit})", size: 16, bold: true);
        return svg.ToString();
    }

    public static string FeatureImportance(IReadOnlyList<string> names, IReadOnlyList<double> importance)
    {
        int rows = Math.Min(names.Count, importance.Count);
        int height = Math.Max(190, 44 + (rows * 26));
        var svg = new Svg(Width, height);
        if (rows == 0) return Empty(svg, "Importance was not computed.");

        var order = new int[rows];
        for (int i = 0; i < rows; i++) order[i] = i;
        Array.Sort(order, (a, b) => importance[b].CompareTo(importance[a]));

        double max = 0;
        foreach (double value in importance) max = Math.Max(max, value);
        if (max <= 0) max = 1;

        const int labelWidth = 230;
        double barLeft = labelWidth + 10;
        double barSpan = Width - barLeft - 60;

        for (int i = 0; i < rows; i++)
        {
            int index = order[i];
            double y = 28 + (i * 26);
            svg.Text(labelWidth, y + 13, names[index], anchor: "end", size: 13);
            double barWidth = barSpan * (importance[index] / max);
            svg.Rect(barLeft, y + 2, barWidth, 14, After);
            svg.Text(
                barLeft + barWidth + 6, y + 13,
                importance[index].ToString("0.000", CultureInfo.InvariantCulture),
                size: 11, fill: Muted);
        }

        return svg.ToString();
    }

    /// <summary>
    /// The error of each input file as a box, before and after correction: the bar is the
    /// median, the box the middle half, the whiskers the 10th to 90th percentiles.
    /// </summary>
    /// <remarks>
    /// The pooled figures average over the files, and a file that sits apart from the others
    /// - an offset of its own, or a wider spread - disappears into that average. One row per
    /// file keeps it visible. The table holds each file's rows consecutively, in input order,
    /// so <paramref name="rowsPerRun"/> is enough to find them.
    /// </remarks>
    public static string ErrorByRun(
        IReadOnlyList<string> names, IReadOnlyList<int> rowsPerRun,
        ReadOnlySpan<double> before, ReadOnlySpan<double> after, string unit)
    {
        int runs = Math.Min(names.Count, rowsPerRun.Count);
        bool paired = after.Length == before.Length;
        int rowHeight = paired ? 30 : 20;
        const int top = 44;
        const int bottom = 52;
        int height = top + bottom + (Math.Max(1, runs) * rowHeight);
        var svg = new Svg(Width, height);
        if (runs == 0) return Empty(svg, "No input files.");

        var boxBefore = new RunBox?[runs];
        var boxAfter = new RunBox?[runs];
        double low = 0, high = 0;
        int start = 0;
        for (int r = 0; r < runs; r++)
        {
            int count = Math.Min(rowsPerRun[r], before.Length - start);
            if (count > 0)
            {
                boxBefore[r] = RunBox.Of(before.Slice(start, count));
                if (paired) boxAfter[r] = RunBox.Of(after.Slice(start, count));
                foreach (RunBox? box in new[] { boxBefore[r], boxAfter[r] })
                {
                    if (box is not RunBox b) continue;
                    low = Math.Min(low, b.P10);
                    high = Math.Max(high, b.P90);
                }
            }

            start += Math.Max(0, count);
        }

        double pad = (high - low) * 0.06;
        if (!(pad > 0)) pad = 1;

        const int labelRight = 262;
        double plotLeft = labelRight + 12;
        double plotRight = Width - Right - 76;
        double plotBottom = top + (runs * rowHeight);
        var x = new Axis(low - pad, high + pad, plotLeft, plotRight);

        for (int r = 0; r < runs; r++)
        {
            double y0 = top + (r * rowHeight);
            if (r % 2 == 0) svg.Rect(Left - 60, y0, Width - Right - Left + 60, rowHeight, Grid, "fill-opacity=\"0.45\"");
            svg.Text(labelRight, y0 + (rowHeight / 2.0) + 4.5, ShortRunName(names[r]), anchor: "end", size: 12);
            svg.Text(Width - Right, y0 + (rowHeight / 2.0) + 4.5,
                (boxBefore[r]?.Rows ?? 0).ToString("N0", CultureInfo.InvariantCulture),
                anchor: "end", size: 11, fill: Muted);

            if (paired)
            {
                DrawRunBox(svg, x, boxBefore[r], y0 + 9.5, 9, Before);
                DrawRunBox(svg, x, boxAfter[r], y0 + 20.5, 9, After);
            }
            else
            {
                DrawRunBox(svg, x, boxBefore[r], y0 + 10, 10, Before);
            }
        }

        svg.Line(x.Map(0), top, x.Map(0), plotBottom, Axis0, 1, "4 3");
        svg.Line(plotLeft, plotBottom, plotRight, plotBottom, Axis0, 1);
        foreach (double tick in x.Ticks(6))
        {
            double px = x.Map(tick);
            svg.Line(px, plotBottom, px, plotBottom + 4, Axis0, 1);
            svg.Text(px, plotBottom + 18, x.Format(tick), anchor: "middle", size: 13, fill: Muted);
        }

        svg.Text((plotLeft + plotRight) / 2, plotBottom + 40, $"mass error ({unit})", anchor: "middle", size: 15);
        svg.Text(Width - Right, top - 8, "matches", anchor: "end", size: 11, fill: Muted);
        Legend(svg, paired);
        return svg.ToString();
    }

    private static void DrawRunBox(Svg svg, Axis x, RunBox? box, double center, double thickness, string color)
    {
        if (box is not RunBox b) return;
        svg.Line(x.Map(b.P10), center, x.Map(b.P90), center, color, 1.2);
        double left = x.Map(b.P25);
        svg.Rect(left, center - (thickness / 2), Math.Max(1, x.Map(b.P75) - left), thickness, color,
            $"fill-opacity=\"0.35\" stroke=\"{color}\" stroke-width=\"1\"");
        double median = x.Map(b.P50);
        svg.Line(median, center - (thickness / 2) - 2, median, center + (thickness / 2) + 2, color, 2.4);
    }

    /// <summary>A file name short enough for a row label: no extension, middle elided.</summary>
    internal static string ShortRunName(string name, int maximum = 40)
    {
        string shortName = System.IO.Path.GetFileName(name);
        foreach (string extension in new[] { ".gz", ".mzML", ".mzXML", ".mzMLb", ".raw", ".d" })
        {
            if (shortName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                shortName = shortName[..^extension.Length];
        }

        if (shortName.Length <= maximum) return shortName;
        int head = (maximum - 3) / 2;
        int tail = maximum - 3 - head;
        return shortName[..head] + "..." + shortName[^tail..];
    }

    /// <summary>Percentiles of one file's error.</summary>
    internal readonly record struct RunBox(double P10, double P25, double P50, double P75, double P90, int Rows)
    {
        public static RunBox Of(ReadOnlySpan<double> values)
        {
            // Subsampled with a fixed stride, as the other percentile helpers here are: a run
            // can hold half a million rows, and five quantiles do not need all of them sorted.
            const int cap = 50000;
            int stride = Math.Max(1, values.Length / cap);
            var sample = new List<double>(Math.Min(values.Length, cap + 1));
            for (int i = 0; i < values.Length; i += stride)
            {
                if (double.IsFinite(values[i])) sample.Add(values[i]);
            }

            if (sample.Count == 0) return new RunBox(0, 0, 0, 0, 0, values.Length);
            sample.Sort();
            double At(double q) => sample[Math.Clamp((int)(q * (sample.Count - 1)), 0, sample.Count - 1)];
            return new RunBox(At(0.10), At(0.25), At(0.50), At(0.75), At(0.90), values.Length);
        }
    }

    /// <summary>
    /// One instrument temperature over the run, one line per input file, colored by input
    /// order.
    /// </summary>
    /// <remarks>
    /// Colored by order rather than given a color each, because a cohort can hold dozens of
    /// files and no categorical palette stays legible that long - while a ramp in input
    /// order, which is usually acquisition order, shows a drift across the batch at a glance.
    /// The ramp stops short of viridis' pale yellow end, which does not read on white.
    /// </remarks>
    public static string TemperatureTraces(
        string sensor, IReadOnlyList<(int Run, MARS.Core.TemperatureData Trace)> traces, int runCount)
    {
        var svg = new Svg(Width, Height);
        double tMin = double.PositiveInfinity, tMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        foreach ((int _, MARS.Core.TemperatureData trace) in traces)
        {
            if (trace.Count == 0) continue;
            tMin = Math.Min(tMin, trace.TimeMinutes[0]);
            tMax = Math.Max(tMax, trace.TimeMinutes[^1]);
            vMin = Math.Min(vMin, trace.MinTemperature);
            vMax = Math.Max(vMax, trace.MaxTemperature);
        }

        if (!(tMax > tMin) || !double.IsFinite(vMin)) return Empty(svg, "No temperature readings.");

        // At least a quarter of a degree of axis, so a sensor that holds steady draws as a
        // flat line rather than as its digitization noise blown up to fill the figure.
        double span = Math.Max(vMax - vMin, 0.25);
        double middle = (vMax + vMin) / 2;
        var x = new Axis(tMin, tMax, Left, Width - Right);
        var y = new Axis(middle - (span * 0.55), middle + (span * 0.55), Top, Height - Bottom, invert: true);
        Frame(svg, x, y, "retention time (min)", $"{sensor} (°C)");

        foreach ((int run, MARS.Core.TemperatureData trace) in traces)
        {
            double t = runCount > 1 ? 0.85 * run / (runCount - 1) : 0.35;
            List<(double X, double Y)> points = Downsample(trace, x, y, 400);
            svg.Polyline(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points),
                ColorOf(Viridis(t)), 1.4);
        }

        if (runCount > 1)
        {
            const int keyWidth = 120;
            double keyLeft = Width - Right - keyWidth - 60;
            for (int i = 0; i < keyWidth; i++)
            {
                svg.Rect(keyLeft + i, 12, 1.4, 9, ColorOf(Viridis(0.85 * i / (keyWidth - 1))));
            }

            svg.Text(keyLeft - 6, 20, "first file", anchor: "end", size: 11, fill: Muted);
            svg.Text(keyLeft + keyWidth + 6, 20, "last file", size: 11, fill: Muted);
        }

        return svg.ToString();
    }

    /// <summary>
    /// A trace reduced to at most this many points, each the mean of a run of consecutive
    /// samples, so a two-hour run sampled every two seconds stays a light polyline.
    /// </summary>
    private static List<(double X, double Y)> Downsample(
        MARS.Core.TemperatureData trace, Axis x, Axis y, int maximum)
    {
        ReadOnlySpan<double> time = trace.TimeMinutes;
        ReadOnlySpan<double> readings = trace.Readings;
        int stride = Math.Max(1, (time.Length + maximum - 1) / maximum);
        var points = new List<(double X, double Y)>(Math.Min(time.Length, maximum + 1));
        for (int i = 0; i < time.Length; i += stride)
        {
            int end = Math.Min(time.Length, i + stride);
            double sumT = 0, sumV = 0;
            int n = 0;
            for (int k = i; k < end; k++)
            {
                if (!double.IsFinite(readings[k])) continue;
                sumT += time[k];
                sumV += readings[k];
                n++;
            }

            if (n > 0) points.Add((x.Map(sumT / n), y.Map(sumV / n)));
        }

        return points;
    }

    // ---- helpers ---------------------------------------------------------------------

    private static string Empty(Svg svg, string message)
    {
        svg.Text(svg.Width / 2.0, svg.Height / 2.0, message, anchor: "middle", fill: Muted);
        return svg.ToString();
    }

    private static void Frame(Svg svg, Axis x, Axis y, string xLabel, string yLabel, bool drawGrid = true)
    {
        foreach (double tick in y.Ticks(6))
        {
            double py = y.Map(tick);
            if (drawGrid) svg.Line(Left, py, Width - Right, py, Grid, 1);
            svg.Text(Left - 8, py + 4, y.Format(tick), anchor: "end", size: 13, fill: Muted);
        }

        foreach (double tick in x.Ticks(7))
        {
            double px = x.Map(tick);
            if (drawGrid) svg.Line(px, Top, px, Height - Bottom, Grid, 1);
            svg.Text(px, Height - Bottom + 17, x.Format(tick), anchor: "middle", size: 13, fill: Muted);
        }

        svg.Line(Left, Height - Bottom, Width - Right, Height - Bottom, Axis0, 1);
        svg.Line(Left, Top, Left, Height - Bottom, Axis0, 1);
        svg.Text(Left + ((Width - Right - Left) / 2.0), Height - 6, xLabel, anchor: "middle", size: 15);
        svg.Text(14, Top + ((Height - Bottom - Top) / 2.0), yLabel, anchor: "middle", size: 15, rotate: -90);
    }

    private static void DrawBars(
        Svg svg, int[] counts, Axis x, Axis y, double low, double high, string fill, double opacity)
    {
        double step = (high - low) / counts.Length;
        double baseline = y.Map(0);
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] == 0) continue;
            double x0 = x.Map(low + (i * step));
            double x1 = x.Map(low + ((i + 1) * step));
            double top = y.Map(counts[i]);
            svg.Rect(x0, top, Math.Max(0.6, x1 - x0), baseline - top, fill,
                $"fill-opacity=\"{opacity.ToString(CultureInfo.InvariantCulture)}\"");
        }
    }

    private static void MedianTrend(
        Svg svg, ReadOnlySpan<double> feature, ReadOnlySpan<double> error,
        Axis x, Axis y, double low, double high, int bins, string stroke)
    {
        var buckets = new List<double>[bins];
        for (int i = 0; i < feature.Length; i++)
        {
            int b = Bucket(feature[i], low, high, bins);
            if (b < 0) continue;
            (buckets[b] ??= new List<double>()).Add(error[i]);
        }

        var points = new List<(double X, double Y)>();
        double step = (high - low) / bins;
        for (int b = 0; b < bins; b++)
        {
            List<double>? values = buckets[b];
            // A bucket with a handful of rows is noise, and a trend line drawn through noise
            // reads as signal. Require enough to make the median mean something.
            if (values is null || values.Count < 20) continue;
            values.Sort();
            points.Add((x.Map(low + ((b + 0.5) * step)), y.Map(values[values.Count / 2])));
        }

        svg.Polyline(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points), stroke, 2);
    }

    private static void Legend(Svg svg, bool hasAfter, string beforeLabel = "before", string afterLabel = "after")
    {
        double x = Left + 4;
        svg.Rect(x, 13, 11, 11, Before);
        svg.Text(x + 17, 24, beforeLabel, size: 13);
        if (!hasAfter) return;
        svg.Rect(x + 110, 13, 11, 11, After);
        svg.Text(x + 130, 24, afterLabel, size: 13);
    }

    private static void ColorBar(Svg svg, double scale, string unit)
    {
        const int steps = 40;
        double barWidth = 150.0;
        double x0 = Width - Right - barWidth;
        for (int i = 0; i < steps; i++)
        {
            double t = ((i / (double)(steps - 1)) * 2) - 1;
            (byte r, byte g, byte b) = Diverging(t * scale, scale);
            svg.Rect(x0 + (i * (barWidth / steps)), 10, (barWidth / steps) + 0.5, 9, $"rgb({r},{g},{b})");
        }

        svg.Text(x0 - 6, 18, $"-{scale.ToString("0.###", CultureInfo.InvariantCulture)}", anchor: "end", size: 9, fill: Muted);
        svg.Text(Width - Right + 2, 18, $"+{scale.ToString("0.###", CultureInfo.InvariantCulture)} {unit}", anchor: "start", size: 9, fill: Muted);
    }

    /// <summary>Places a density buffer in the plot area, scaled to fill it.</summary>
    private static void Raster(Svg svg, byte[] pixels, int xBins, int yBins) =>
        svg.Image(Left, Top, Width - Right - Left, Height - Bottom - Top, Png.DataUri(pixels, xBins, yBins));

    /// <summary>
    /// Fills the buffer with the panel background, so an empty cell is not black.
    /// </summary>
    /// <remarks>
    /// A near-white constant rather than the theme's background variable: this is a raster,
    /// so it cannot follow the reader's color scheme the way the vector layers do. The
    /// density ramps run light-to-dark, which reads correctly on either theme.
    /// </remarks>
    private static void FillBackground(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 252;
            pixels[i + 1] = 252;
            pixels[i + 2] = 253;
        }
    }

    private static void SetPixel(byte[] pixels, int width, int x, int y, (byte R, byte G, byte B) color)
    {
        int offset = ((y * width) + x) * 3;
        pixels[offset] = color.R;
        pixels[offset + 1] = color.G;
        pixels[offset + 2] = color.B;
    }

    /// <summary>Blue-white-red, so the sign of the error is readable and zero is blank.</summary>
    private static (byte R, byte G, byte B) Diverging(double value, double scale)
    {
        // Quantized to 32 steps, finer than the eye resolves on a diverging ramp, and a
        // limited palette is what lets deflate compress the panel down to a few kilobytes.
        double t = Math.Round(Math.Clamp(value / scale, -1, 1) * 32) / 32;
        if (t < 0)
        {
            double k = -t;
            return ((byte)(255 - (k * 190)), (byte)(255 - (k * 130)), 255);
        }

        return (255, (byte)(255 - (t * 150)), (byte)(255 - (t * 165)));
    }

    private static (byte R, byte G, byte B) Density(double intensity)
    {
        double t = Math.Round(Math.Clamp(intensity, 0, 1) * 24) / 24;
        return ((byte)(238 - (t * 200)), (byte)(242 - (t * 150)), (byte)(248 - (t * 60)));
    }

    private static int Bucket(double value, double low, double high, int bins)
    {
        if (double.IsNaN(value) || value < low || value > high) return -1;
        int b = (int)((value - low) / (high - low) * bins);
        return Math.Clamp(b, 0, bins - 1);
    }

    private static int[] Bin(ReadOnlySpan<double> values, double low, double high, int bins)
    {
        var counts = new int[bins];
        foreach (double value in values)
        {
            int b = Bucket(value, low, high, bins);
            if (b >= 0) counts[b]++;
        }

        return counts;
    }

    private static (double Min, double Max) Range(ReadOnlySpan<double> values)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (double value in values)
        {
            if (double.IsNaN(value)) continue;
            if (value < min) min = value;
            if (value > max) max = value;
        }

        return double.IsInfinity(min) ? (0, 1) : (min, max);
    }

    private static double SymmetricLimit(ReadOnlySpan<double> values, double quantile)
    {
        double limit = Math.Max(
            Math.Abs(Percentile(values, 1 - quantile)),
            Math.Abs(Percentile(values, quantile)));
        return limit > 0 ? limit : 1;
    }

    private static double Percentile(ReadOnlySpan<double> values, double quantile)
    {
        if (values.Length == 0) return 0;

        // Sampled rather than sorting nine million rows to place an axis limit. The stride
        // is deterministic, so the same input always yields the same figure.
        const int cap = 20000;
        int stride = Math.Max(1, values.Length / cap);
        var sample = new List<double>(Math.Min(cap + 1, values.Length));
        for (int i = 0; i < values.Length; i += stride)
        {
            if (!double.IsNaN(values[i])) sample.Add(values[i]);
        }

        if (sample.Count == 0) return 0;
        sample.Sort();
        int index = Math.Clamp((int)(quantile * (sample.Count - 1)), 0, sample.Count - 1);
        return sample[index];
    }
}
