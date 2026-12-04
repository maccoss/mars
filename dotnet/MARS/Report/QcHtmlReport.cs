// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// The single-file HTML QC report.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using MARS.Core;

namespace MARS.Report;

/// <summary>
/// Writes the QC figures and summary as one self-contained HTML file.
///
/// Self-contained is the requirement, not a nicety: the report is meant to be attached to
/// an email and opened by someone who does not have the data, the tool, or a network path
/// back to either. Everything is inline - the figures are SVG elements in the markup, the
/// styling is one embedded stylesheet, and there is no script. Nothing is fetched when the
/// file is opened, which also means it renders in mail clients that block remote content.
/// </summary>
public static class QcHtmlReport
{
    /// <summary>Per-row data the figures are drawn from.</summary>
    public sealed class Data
    {
        public required double[] ErrorBefore { get; init; }

        /// <summary>Error left after the model's correction. Empty when no model was fitted.</summary>
        public required double[] ErrorAfter { get; init; }

        public required double[] RetentionTime { get; init; }

        public required double[] FragmentMz { get; init; }

        /// <summary>Feature name to per-row values, in model order.</summary>
        public required IReadOnlyList<(string Name, double[] Values)> Features { get; init; }

        public required IReadOnlyList<string> ImportanceNames { get; init; }

        public required IReadOnlyList<double> Importance { get; init; }

        /// <summary>Cross-validation results, or null when a single model was fitted.</summary>
        public CrossValidationReport? CrossValidation { get; init; }

        /// <summary>Input file names, in input order.</summary>
        public IReadOnlyList<string> RunNames { get; init; } = Array.Empty<string>();

        /// <summary>
        /// Rows matched from each input file, in input order. The rows of one file are
        /// consecutive, so this places every row in its file.
        /// </summary>
        public IReadOnlyList<int> RowsPerRun { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Temperature traces by feature name, each with the input file index it was read for.
        /// Empty when no temperature directory was given.
        /// </summary>
        public IReadOnlyList<(string Name, IReadOnlyList<(int Run, TemperatureData Trace)> Traces)> Temperatures
        {
            get;
            init;
        } = Array.Empty<(string, IReadOnlyList<(int, TemperatureData)>)>();
    }

    /// <param name="statistics">Training statistics, or null when no model was fitted.</param>
    /// <param name="uncorrected">
    /// Summary of the uncorrected error. Used when <paramref name="statistics"/> is null,
    /// which is the `mars qc` case: there is no before-and-after to show, but the error
    /// that is there is the whole point of the report.
    /// </param>
    public static void Write(
        string path,
        Data data,
        TrainingStatistics? statistics,
        MatchStatistics matchStatistics,
        IReadOnlyList<string> inputFiles,
        string toleranceDescription,
        string version,
        ErrorSummary? uncorrected = null,
        ErrorScale? scale = null,
        IReadOnlyDictionary<string, WindowPlacement>? placementByFile = null)
    {
        scale ??= ErrorScale.Th;

        // The charts are drawn from per-row values, so on a ppm report the rows themselves are
        // converted once here and every chart below is already on the right scale.
        double[] errorBefore = scale.Convert(data.ErrorBefore, data.FragmentMz);
        double[] errorAfter = scale.Convert(data.ErrorAfter, data.FragmentMz);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var html = new StringBuilder(1 << 20);
        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        html.Append("<title>MARS QC report</title>");
        html.Append("<style>").Append(Style).Append("</style></head><body><main>");

        html.Append("<h1>MARS QC report</h1>");
        if (statistics is null)
            html.Append("<p class=\"sub\">Pre-calibration. No model was fitted.</p>");
        html.Append("<p class=\"sub\">MARS ").Append(Svg.Escape(version)).Append(" &middot; ")
            .Append(inputFiles.Count.ToString("N0", CultureInfo.InvariantCulture))
            .Append(inputFiles.Count == 1 ? " input file" : " input files").Append("</p>");

        AppendWindowPlacement(html, placementByFile);
        AppendVerdict(html, statistics, uncorrected, data.CrossValidation, scale);
        AppendSummaryTables(
            html, statistics, uncorrected, matchStatistics, inputFiles, toleranceDescription, scale,
            crossValidated: data.CrossValidation is not null);

        bool corrected = data.ErrorAfter.Length == data.ErrorBefore.Length;

        Figure(html, "Mass error distribution",
            corrected
                ? "The uncorrected error against what is left in these files after correction. "
                  + "If these two distributions are not visibly different, the model found "
                  + "nothing to remove."
                : "The mass error as measured, before any correction. Its width is what a model "
                  + "would have to work with; how much of it is removable is what calibrating "
                  + "would show.",
            Charts.ErrorHistogram(errorBefore, errorAfter, scale.Unit));

        Figure(html, "Error across retention time and fragment m/z",
            corrected
                ? "Median error per cell, both panels on one color scale so they can be compared "
                  + "directly. Structure on the left is the systematic component MARS exists to "
                  + "remove; the right panel washing out is the goal. Blank cells held too few "
                  + "fragments to take a median from."
                : "Median error per cell. Visible structure - bands, gradients, blocks - is "
                  + "systematic error, and systematic error is the kind MARS can remove. A "
                  + "featureless panel means the error is mostly noise. Blank cells held too few "
                  + "fragments to take a median from.",
            Charts.ErrorHeatmapPair(
                data.RetentionTime, data.FragmentMz, errorBefore, errorAfter, scale.Unit));

        if (data.RunNames.Count > 1 && data.RowsPerRun.Count == data.RunNames.Count)
        {
            Figure(html, "Error by input file",
                corrected
                    ? "Each file's error before and after correction: the bar is the median, the "
                      + "box the middle half of the fragments, the whiskers the 10th to 90th "
                      + "percentile. A file whose box sits off zero before correction has an "
                      + "offset of its own. After correction every box should be centered on "
                      + "zero and about as wide as the rest; one that is not is a file the model "
                      + "fits worse than the others. These are the files the model was fitted to "
                      + "- cross-validating by file (--cv-by-file) says how each would fare unseen."
                    : "Each file's error as measured: the bar is the median, the box the middle "
                      + "half of the fragments, the whiskers the 10th to 90th percentile. Files "
                      + "whose boxes sit at different offsets need correcting differently, which "
                      + "a model can only learn if something it is given tells the files apart.",
                Charts.ErrorByRun(data.RunNames, data.RowsPerRun, errorBefore, errorAfter, scale.Unit));
        }

        AppendCrossValidation(html, data.CrossValidation, scale, data.RunNames);

        if (data.Importance.Count > 0)
        {
            Figure(html, "Feature importance",
                "Permutation importance: how much the validation error degrades when one feature "
                + "is shuffled. A feature near zero is carrying no weight and could be dropped.",
                Charts.FeatureImportance(PrettyNames(data.ImportanceNames), data.Importance));
        }

        AppendTemperatures(html, data.Temperatures, data.RunNames.Count);

        if (data.Features.Count > 0)
        {
            html.Append("<h2>Error against each feature</h2>");
            html.Append("<p class=\"note\">Each panel is a density of fragments by feature value "
                      + "and error, colored on a square-root scale in fragments per cell; the "
                      + "before and after panels share one scale, so the same color is the same "
                      + "count in both, and an empty cell is white. The line is the median error "
                      + "per column, drawn only where a column holds at least 100 fragments, and "
                      + "it is the part to read: a sloped line is a real dependence"
                      + (corrected
                          ? ", and a flat line in the right panel means the model captured it. "
                          : " that a model could exploit; a flat line means this feature says "
                            + "nothing about the error here. ")
                      + "Features that span several orders of magnitude, such as ion counts, "
                      + "are drawn on a log axis, with the fragments where the feature is exactly "
                      + "zero in a separate column to its left, marked with their median error.</p>");
        }

        foreach ((string name, double[] values) in data.Features)
        {
            Figure(html, Pretty(name), null,
                Charts.FeatureVersusErrorPair(
                    values, errorBefore, errorAfter, Pretty(name), scale.Unit));
        }

        html.Append("</main></body></html>");
        File.WriteAllText(path, html.ToString(), new UTF8Encoding(false));
    }

    private static void AppendVerdict(
        StringBuilder html, TrainingStatistics? statistics, ErrorSummary? uncorrected,
        CrossValidationReport? crossValidation, ErrorScale scale)
    {
        if (statistics is null)
        {
            AppendPreCalibrationVerdict(html, uncorrected, scale);
            return;
        }

        double before = (scale.Pick(statistics.Before, statistics.BeforePpm) ?? statistics.Before).Mad;
        double after = (scale.Pick(statistics.After, statistics.AfterPpm) ?? statistics.After).Mad;
        if (!(before > 0)) return;

        double reduction = 100 * (1 - (after / before));
        // Say what the numbers mean rather than leaving the reader to decide what counts as
        // a good result. A run with little systematic error left is a legitimate outcome and
        // should not read as a failure.
        string verdict = reduction switch
        {
            >= 25 => "The correction removed a substantial part of the mass error.",
            >= 10 => "The correction removed a modest part of the mass error.",
            >= 2 => "The correction changed little. This data was already close to calibrated.",
            _ => "The correction removed essentially nothing. There is no systematic error here "
                 + "to remove, and the corrected file is little different from the input.",
        };

        html.Append("<div class=\"verdict\"><strong>")
            .Append(reduction.ToString("0.0", CultureInfo.InvariantCulture))
            .Append("% reduction</strong> in median absolute deviation, ")
            .Append(scale.Format(before)).Append(" &rarr; ")
            .Append(scale.Format(after)).Append(' ').Append(scale.Unit).Append(". ")
            .Append(verdict);

        if (crossValidation is CrossValidationReport cv)
        {
            // Two numbers, two questions. The one above is what these files now look like;
            // this is what the same procedure achieves on a run it was not fitted to.
            FoldMetrics outOfFold = scale.Pick(cv.OutOfFold, cv.OutOfFoldPpm);
            html.Append(" On data not used to fit, cross-validation puts it at ")
                .Append(scale.Format(outOfFold.Mad)).Append(' ').Append(scale.Unit).Append(" (")
                .Append(outOfFold.MadReduction.ToString("0.0", CultureInfo.InvariantCulture))
                .Append("%).");
        }

        html.Append("</div>");
    }

    /// <summary>
    /// What `mars qc` can honestly say: how big the error is, and how much of it is a plain
    /// offset. It cannot say how much is removable - only fitting a model answers that - so
    /// it does not pretend to.
    /// </summary>
    private static void AppendPreCalibrationVerdict(
        StringBuilder html, ErrorSummary? uncorrected, ErrorScale scale)
    {
        if (uncorrected is not ErrorSummary summary || summary.Count == 0) return;

        html.Append("<div class=\"verdict\"><strong>")
            .Append(scale.Format(summary.Mad)).Append(' ').Append(scale.Unit)
            .Append("</strong> median absolute deviation across ")
            .Append(summary.Count.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" matched fragments, with a median of ")
            .Append(scale.Format(summary.Median)).Append(' ').Append(scale.Unit).Append(". ");

        // A median well away from zero is a straight offset across the whole run, which is
        // the most obviously correctable thing there is.
        double bias = Math.Abs(summary.Median);
        html.Append(bias > summary.Mad * 0.5
            ? "The median is a long way from zero, so a systematic offset runs through the "
              + "whole cohort. That part is straightforwardly correctable."
            : "The median is close to zero, so there is no large constant offset. Whether the "
              + "spread is systematic enough to remove is what fitting a model would show.");

        html.Append(" Run <code>mars calibrate</code> to find out how much of this is "
                  + "removable.</div>");
    }

    /// <summary>
    /// Per-fold accuracy and the spread across folds.
    /// </summary>
    /// <remarks>
    /// The spread is the point. One held-out number says how the model did on one split;
    /// five say whether that number was luck. A tight spread means the estimate is stable,
    /// a wide one means the cohort has regions the model handles very differently and the
    /// headline figure is an average over them.
    /// </remarks>
    private static void AppendTemperatures(
        StringBuilder html,
        IReadOnlyList<(string Name, IReadOnlyList<(int Run, TemperatureData Trace)> Traces)> temperatures,
        int runCount)
    {
        if (temperatures.Count == 0) return;

        html.Append("<h2>Instrument temperatures</h2>");
        html.Append("<p class=\"note\">Each sensor's reading across the run, one line per input "
                  + "file, from the logs in the temperature directory. What a temperature can tell "
                  + "the model depends on how far it moves. Within a run it can follow drift "
                  + "along the gradient. Between runs it can only tell the runs apart, which "
                  + "helps a new run only if that run's temperature falls inside the range seen "
                  + "here. A sensor that barely moves carries nothing either way.</p>");

        foreach ((string name, IReadOnlyList<(int Run, TemperatureData Trace)> traces) in temperatures)
        {
            (double within, double across) = TemperatureSpread(traces);
            string caption =
                $"Moves by up to {within.ToString("0.0", CultureInfo.InvariantCulture)} °C within a run, "
                + $"and its median moves by {across.ToString("0.0", CultureInfo.InvariantCulture)} °C "
                + $"between runs ({traces.Count} of {runCount} files have a log).";
            Figure(html, Pretty(name), caption,
                Charts.TemperatureTraces(Pretty(name), traces, Math.Max(runCount, 1)));
        }
    }

    /// <summary>
    /// The largest range within any one run, and the range of the per-run medians.
    /// </summary>
    /// <remarks>
    /// Ranges between the 1st and 99th percentiles, so a single glitched reading does not set
    /// the figure.
    /// </remarks>
    internal static (double Within, double Across) TemperatureSpread(
        IReadOnlyList<(int Run, TemperatureData Trace)> traces)
    {
        double within = 0;
        var medians = new List<double>(traces.Count);
        foreach ((int _, TemperatureData trace) in traces)
        {
            if (trace.Count == 0) continue;
            double[] sorted = trace.Readings.ToArray();
            Array.Sort(sorted);
            double At(double q) => sorted[Math.Clamp((int)(q * (sorted.Length - 1)), 0, sorted.Length - 1)];
            within = Math.Max(within, At(0.99) - At(0.01));
            medians.Add(At(0.5));
        }

        if (medians.Count == 0) return (0, 0);
        medians.Sort();
        return (within, medians[^1] - medians[0]);
    }

    private static void AppendCrossValidation(
        StringBuilder html, CrossValidationReport? cv, ErrorScale scale, IReadOnlyList<string> runNames)
    {
        if (cv is null) return;

        FoldMetrics[] perFold = cv.PerFold;
        if (scale.IsPpm && cv.PerFoldPpm is FoldMetrics[] ppmFolds) perFold = ppmFolds;
        FoldMetrics pooled = scale.Pick(cv.OutOfFold, cv.OutOfFoldPpm);
        FoldMetrics inSample = scale.Pick(cv.InSample, cv.InSamplePpm);

        html.Append("<h2>Cross-validation</h2>");
        if (cv.ByRun)
        {
            html.Append("<p class=\"note\">")
                .Append(cv.Folds.ToString(CultureInfo.InvariantCulture))
                .Append(" folds, one per input file. Every row was scored by a model fitted to the "
                      + "other files only, so these figures estimate what a frozen model does to "
                      + "a run it has never seen - what mars apply does to new data. That is a "
                      + "stricter test than splitting by peptide: anything that tells one run "
                      + "from another, such as acquisition time, is of no help on a run the "
                      + "model did not see. The figures elsewhere describe these files, which the "
                      + "applied model was fitted to.</p>");
        }
        else
        {
            html.Append("<p class=\"note\">")
                .Append(cv.Folds.ToString(CultureInfo.InvariantCulture))
                .Append(" folds split by peptide, over ")
                .Append(cv.Groups.ToString("N0", CultureInfo.InvariantCulture))
                .Append(" peptides. Every row was scored by a model that never saw its peptide, "
                      + "so these figures estimate what this correction would achieve on peptides "
                      + "it was not fitted to. The held-out peptides still come from these runs, "
                      + "so the estimate does not cover a new run; --cv-by-file does. The figures "
                      + "elsewhere describe these files, which the applied model was fitted to - "
                      + "as mass calibration normally is.</p>");
        }

        html.Append("<figure><table class=\"folds\">");
        html.Append("<tr><th>fold</th><th class=\"num\">rows</th><th class=\"num\">MAD (")
            .Append(scale.Unit).Append(")</th><th class=\"num\">RMS (").Append(scale.Unit)
            .Append(")</th><th class=\"num\">reduction</th>"
                  + "<th class=\"num\">Pearson r</th></tr>");

        for (int i = 0; i < perFold.Length; i++)
        {
            FoldMetrics fold = perFold[i];
            html.Append("<tr><td>").Append(i + 1);
            if (cv.RunOfFold is int[] runOfFold && i < runOfFold.Length
                && runOfFold[i] >= 0 && runOfFold[i] < runNames.Count)
            {
                html.Append(" &middot; ").Append(Svg.Escape(Charts.ShortRunName(runNames[runOfFold[i]])));
            }

            html.Append("</td>")
                .Append("<td class=\"num\">").Append(fold.Rows.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
                .Append("<td class=\"num\">").Append(scale.Format(fold.Mad)).Append("</td>")
                .Append("<td class=\"num\">").Append(scale.Format(fold.Rms)).Append("</td>")
                .Append("<td class=\"num\">").Append(fold.MadReduction.ToString("0.0", CultureInfo.InvariantCulture)).Append("%</td>")
                .Append("<td class=\"num\">").Append(Format(fold.PearsonR)).Append("</td></tr>");
        }

        html.Append("<tr class=\"total\"><td>pooled</td>")
            .Append("<td class=\"num\">").Append(pooled.Rows.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
            .Append("<td class=\"num\">").Append(scale.Format(pooled.Mad)).Append("</td>")
            .Append("<td class=\"num\">").Append(scale.Format(pooled.Rms)).Append("</td>")
            .Append("<td class=\"num\">").Append(pooled.MadReduction.ToString("0.0", CultureInfo.InvariantCulture)).Append("%</td>")
            .Append("<td class=\"num\">").Append(Format(pooled.PearsonR)).Append("</td></tr>");

        html.Append("<tr class=\"spread\"><td>spread</td><td class=\"num\"></td>")
            .Append("<td class=\"num\">")
            .Append(PlusMinus(CrossValidationReport.Spread(perFold, static f => f.Mad), scale)).Append("</td>")
            .Append("<td class=\"num\">")
            .Append(PlusMinus(CrossValidationReport.Spread(perFold, static f => f.Rms), scale)).Append("</td>")
            .Append("<td class=\"num\">").Append(PlusMinus(cv.MadReductionSpread)).Append("</td>")
            .Append("<td class=\"num\">").Append(PlusMinus(cv.PearsonRSpread)).Append("</td></tr>");

        html.Append("</table><figcaption>Spread is the standard deviation across folds.</figcaption>");
        html.Append("</figure>");

        var foldMad = new double[perFold.Length];
        var foldR = new double[perFold.Length];
        for (int i = 0; i < perFold.Length; i++)
        {
            foldMad[i] = perFold[i].Mad;
            foldR[i] = perFold[i].PearsonR;
        }

        Figure(html, null,
            "Each fold's accuracy against the pooled figure. Folds sitting close together mean "
            + "the estimate is stable and the pooled number can be read as-is; folds scattered "
            + "across the band mean the cohort has regions the model handles very differently, "
            + "and the pooled number is an average over them.",
            Charts.FoldSpread(
                foldMad, pooled.Mad, CrossValidationReport.Spread(perFold, static f => f.Mad), scale.Unit,
                "Median absolute deviation of the residual"));

        Figure(html, null, null,
            Charts.FoldSpread(foldR, pooled.PearsonR, cv.PearsonRSpread, "r", "Pearson correlation"));

        html.Append("<div class=\"verdict\"><strong>Gap ")
            .Append(scale.Format(pooled.Mad - inSample.Mad)).Append(' ').Append(scale.Unit)
            .Append(".</strong> The correction leaves ")
            .Append(scale.Format(inSample.Mad)).Append(' ').Append(scale.Unit)
            .Append(" on the data it was fitted to and ")
            .Append(scale.Format(pooled.Mad)).Append(' ').Append(scale.Unit)
            .Append(cv.ByRun ? " on files it had not seen. " : " on peptides it had not seen. ")
            .Append(OptimismVerdict(pooled.Mad - inSample.Mad, pooled.Mad))
            .Append("</div>");
    }

    private static string PlusMinus(double value, ErrorScale scale) =>
        double.IsNaN(value) ? "n/a" : "+/-" + scale.Format(value);

    private static string PlusMinus(double value) =>
        double.IsNaN(value) ? "n/a" : "+/-" + value.ToString("0.0000", CultureInfo.InvariantCulture);

    /// <param name="gap">Out-of-fold minus in-sample, on the report's scale.</param>
    /// <param name="outOfFold">Out-of-fold MAD on the same scale, to judge the gap against.</param>
    private static string OptimismVerdict(double gap, double outOfFold)
    {
        if (!(outOfFold > 0)) return "The gap cannot be assessed.";

        double relative = gap / outOfFold;
        return relative switch
        {
            < 0.05 => "The gap is negligible, so the fit describes the instrument rather than "
                      + "the particular peptides in this run.",
            < 0.15 => "The gap is modest.",
            < 0.30 => "The gap is substantial - the fit leans on the particular peptides in this "
                      + "run, so reusing this model elsewhere would do less well.",
            _ => "The gap is large. The fit is thin, and this model should not be reused on "
                 + "other runs.",
        };
    }

    private static void AppendSummaryTables(
        StringBuilder html, TrainingStatistics? statistics, ErrorSummary? uncorrected,
        MatchStatistics matchStatistics, IReadOnlyList<string> inputFiles,
        string toleranceDescription, ErrorScale scale, bool crossValidated)
    {
        html.Append("<div class=\"grid\">");

        html.Append("<section><h2>Matching</h2><table>");
        Row(html, "Spectra examined", matchStatistics.SpectraSeen.ToString("N0", CultureInfo.InvariantCulture));
        Row(html, "Fragments matched", matchStatistics.FragmentsMatched.ToString("N0", CultureInfo.InvariantCulture));
        Row(html, "Library precursors matched", matchStatistics.UniqueEntriesMatched.ToString("N0", CultureInfo.InvariantCulture));
        Row(html, "Tolerance", toleranceDescription);
        html.Append("</table></section>");

        if (statistics is not null)
        {
            html.Append("<section><h2>Model</h2><table>");
            // Under cross-validation the model is fitted on every row and each row is also
            // predicted once out of fold, so there is no train/validation split to name: the
            // rows say what was done instead, as the text report does.
            Row(
                html, crossValidated ? "Fitted on" : "Training rows",
                statistics.RowsTrain.ToString("N0", CultureInfo.InvariantCulture));
            Row(
                html, crossValidated ? "Out-of-fold rows" : "Held out",
                statistics.RowsValidation.ToString("N0", CultureInfo.InvariantCulture));
            // Train and validation MAE come off the model, which is fitted in Th whatever the
            // report is drawn in, so these two stay in Th and say so.
            Row(html, crossValidated ? "On this data MAE" : "Train MAE", Format(statistics.TrainMae) + " Th");
            if (statistics.RowsValidation > 0)
            {
                // Under cross-validation ValidationMae carries the out-of-fold median absolute
                // deviation, not a mean absolute error, so the row is named for what it holds.
                // The text report makes the same distinction.
                Row(
                    html, crossValidated ? "Out-of-fold MAD" : "Validation MAE",
                    Format(statistics.ValidationMae) + " Th");
            }
            html.Append("</table></section>");

            ErrorSummary before = scale.Pick(statistics.Before, statistics.BeforePpm) ?? statistics.Before;
            ErrorSummary after = scale.Pick(statistics.After, statistics.AfterPpm) ?? statistics.After;

            html.Append("<section><h2>Mass error (").Append(scale.Unit).Append(")</h2><table>");
            html.Append("<tr><th></th><th>before</th><th>after</th></tr>");
            Row3(html, "Median absolute deviation", before.Mad, after.Mad, scale);
            Row3(html, "Standard deviation", before.StdDev, after.StdDev, scale);
            Row3(html, "RMS", before.Rms, after.Rms, scale);
            Row3(html, "Median", before.Median, after.Median, scale);
            html.Append("</table></section>");
        }
        else if (uncorrected is ErrorSummary summary)
        {
            html.Append("<section><h2>Mass error</h2><table>");
            Row(html, "Median absolute deviation", scale.Format(summary.Mad) + " " + scale.Unit);
            Row(html, "Standard deviation", scale.Format(summary.StdDev) + " " + scale.Unit);
            Row(html, "RMS", scale.Format(summary.Rms) + " " + scale.Unit);
            Row(html, "Median", scale.Format(summary.Median) + " " + scale.Unit);
            Row(html, "Mean absolute error", scale.Format(summary.Mae) + " " + scale.Unit);
            html.Append("</table></section>");
        }

        html.Append("<section><h2>Input files</h2><ul class=\"files\">");
        foreach (string file in inputFiles)
            html.Append("<li>").Append(Svg.Escape(Path.GetFileName(file))).Append("</li>");
        html.Append("</ul></section>");

        html.Append("</div>");
    }

    /// <summary>Where each run's matching window ended up, and whether it looks right.</summary>
    /// <remarks>
    /// Placed above the verdict and every figure because this is the one failure they cannot
    /// show. A window that has drifted onto an isotope of the fragment produces residuals as
    /// tight as a correct match, so the distribution, the heatmaps and the cross-validation
    /// all read normally while the correction is a whole isotope spacing wrong. A reader who
    /// scrolls no further than the verdict still sees it.
    /// </remarks>
    private static void AppendWindowPlacement(
        StringBuilder html, IReadOnlyDictionary<string, WindowPlacement>? placementByFile)
    {
        if (placementByFile is null || placementByFile.Count == 0) return;

        bool suspect = false;
        foreach (WindowPlacement placement in placementByFile.Values)
        {
            if (placement.Suspect) suspect = true;
        }

        html.Append("<div class=\"verdict").Append(suspect ? " alert" : string.Empty).Append("\">");
        html.Append("<p><strong>Matching window</strong></p>");

        if (suspect)
        {
            html.Append("<p>The matched errors in at least one run below do not sit inside the ")
                .Append("matching window the way a real fragment population does, so the window ")
                .Append("is probably not over the monoisotopic peaks and what was matched is ")
                .Append("noise or an isotope of the fragment. <strong>Treat every figure in this ")
                .Append("report as unreliable.</strong> An isotope match trains and reports ")
                .Append("exactly like a real one, so the accuracy figures will not show it.</p>");
        }

        html.Append("<ul class=\"files\">");
        foreach (KeyValuePair<string, WindowPlacement> entry in placementByFile)
        {
            html.Append("<li>").Append(Svg.Escape(entry.Key)).Append(": ");

            html.Append(entry.Value.CentreTh != 0
                ? "centred at "
                  + Svg.Escape(entry.Value.CentreTh.ToString(
                      "+0.000;-0.000", CultureInfo.InvariantCulture))
                  + " Th (m/z anchor); "
                : "centred on the library m/z; ");

            html.Append(Svg.Escape(entry.Value.Describe()));
            if (entry.Value.Suspect) html.Append(" &mdash; <strong>suspect</strong>");
            html.Append("</li>");
        }

        html.Append("</ul></div>");
    }

    private static void Row(StringBuilder html, string label, string value) =>
        html.Append("<tr><td>").Append(Svg.Escape(label)).Append("</td><td class=\"num\">")
            .Append(Svg.Escape(value)).Append("</td></tr>");

    private static void Row3(
        StringBuilder html, string label, double before, double after, ErrorScale scale) =>
        html.Append("<tr><td>").Append(Svg.Escape(label)).Append("</td><td class=\"num\">")
            .Append(scale.Format(before)).Append("</td><td class=\"num\">")
            .Append(scale.Format(after)).Append("</td></tr>");

    private static string Format(double value) =>
        double.IsNaN(value) ? "n/a" : value.ToString("0.0000", CultureInfo.InvariantCulture);

    /// <summary>
    /// Readable name for a feature, for titles and axis labels.
    /// </summary>
    /// <remarks>
    /// The underscored names are the model's own vocabulary and stay that way everywhere they
    /// are data - the model file, the CSV dumps, the parity comparison against the Python
    /// implementation - because they are identifiers there and have to match exactly. This is
    /// only what a reader sees.
    /// </remarks>
    private static string[] PrettyNames(IReadOnlyList<string> features)
    {
        var pretty = new string[features.Count];
        for (int i = 0; i < features.Count; i++) pretty[i] = Pretty(features[i]);
        return pretty;
    }

    private static string Pretty(string feature) => feature switch
    {
        "precursor_mz" => "precursor m/z",
        "fragment_mz" => "fragment m/z",
        "log_tic" => "log10 TIC",
        "log_intensity" => "log10 peak intensity",
        "absolute_time" => "acquisition time (s)",
        "injection_time" => "injection time (s)",
        "tic_injection_time" => "TIC x injection time",
        "fragment_ions" => "fragment ions",
        "rfa2_temp" => "RFA2 temperature",
        "rfc2_temp" => "RFC2 temperature",
        "rfa1_temp" => "RFA1 temperature",
        "rfc1_temp" => "RFC1 temperature",
        _ => PrettyWindow(feature),
    };

    /// <summary>
    /// The space-charge features, whose names encode an m/z window: ions_above_1_2 counts the
    /// ions between 1 and 2 Th above the fragment.
    /// </summary>
    private static string PrettyWindow(string feature)
    {
        string readable = feature.Replace('_', ' ');
        (string Suffix, string Window)[] windows =
        {
            (" 0 1", " +0 to 1 Th"), (" 1 2", " +1 to 2 Th"), (" 2 3", " +2 to 3 Th"),
        };

        foreach ((string suffix, string window) in windows)
        {
            if (readable.EndsWith(suffix, StringComparison.Ordinal))
                return readable[..^suffix.Length] + window;
        }

        return readable;
    }

    private static void Figure(StringBuilder html, string? title, string? caption, string svg)
    {
        html.Append("<figure>");
        if (title is not null) html.Append("<h3>").Append(Svg.Escape(title)).Append("</h3>");
        if (caption is not null) html.Append("<figcaption>").Append(Svg.Escape(caption)).Append("</figcaption>");
        html.Append(svg).Append("</figure>");
    }

    // Light and dark are both handled, because a report that is emailed gets opened in
    // whatever the recipient happens to use.
    // White, deliberately, rather than following the reader's system theme. A QC report gets
    // printed, pasted into a slide, and read next to figures from other tools, all of which
    // assume a white page - and the density rasters cannot follow a theme anyway, so a dark
    // surround would leave them sitting in a bright rectangle.
    private const string Style = """
        :root {
          --bg: #ffffff; --fg: #1a1d21; --muted: #5b6169; --grid: #e6e9ec;
          --axis: #8b939b; --card: #ffffff; --border: #d9dee3; --accent: #3f7fbf;
        }
        * { box-sizing: border-box; }
        body {
          margin: 0; background: var(--bg); color: var(--fg);
          font: 15px/1.55 system-ui, -apple-system, "Segoe UI", sans-serif;
        }
        main { max-width: 940px; margin: 0 auto; padding: 32px 20px 64px; }
        h1 { font-size: 25px; margin: 0 0 4px; }
        h2 { font-size: 16px; margin: 30px 0 10px; letter-spacing: .01em; }
        h3 { font-size: 15px; margin: 0 0 4px; }
        .sub { color: var(--muted); margin: 0 0 20px; font-size: 13px; }
        .verdict {
          background: #f6f8fa; border: 1px solid var(--border); border-left: 3px solid var(--accent);
          border-radius: 4px; padding: 12px 14px; margin: 0 0 22px;
        }
        .verdict.alert { background: #fff8e6; border-color: #e3c97e; border-left-color: #b8860b; }
        .note { color: var(--muted); font-size: 13px; margin: 0 0 16px; }
        .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 18px; }
        section { background: #f9fafb; border: 1px solid var(--border); border-radius: 4px; padding: 12px 14px; }
        section h2 { margin-top: 0; }
        table { width: 100%; border-collapse: collapse; font-size: 13px; }
        td, th { padding: 3px 0; text-align: left; vertical-align: top; }
        th { color: var(--muted); font-weight: 500; font-size: 12px; }
        .num { text-align: right; font-variant-numeric: tabular-nums; }
        .files { margin: 0; padding-left: 18px; font-size: 13px; word-break: break-all; }
        figure {
          margin: 20px 0 0; padding: 14px; background: #ffffff;
          border: 1px solid var(--border); border-radius: 4px;
        }
        figcaption { color: var(--muted); font-size: 13px; margin: 8px 0 0; }
        table.folds { font-size: 13px; }
        table.folds th, table.folds td { padding: 4px 10px 4px 0; }
        table.folds tr.total td { border-top: 1px solid var(--border); font-weight: 600; }
        table.folds tr.spread td { color: var(--muted); }
        svg { display: block; }
        """;
}
