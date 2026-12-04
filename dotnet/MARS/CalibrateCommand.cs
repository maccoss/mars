// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// Ported from the calibrate command in mars/cli.py.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using MARS.Core;
using MARS.IO;
using MARS.Pwiz;
using MARS.Report;

namespace MARS.Cli;

public static class CalibrateCommand
{
    public static int Run(CommandLineArgs args)
    {
        if (args.Flag("help", "h"))
        {
            PrintHelp();
            return Program.ExitSuccess;
        }

        Log.Verbose = args.Flag("verbose", "v");

        var patterns = new List<string>(args.Strings("mzml", "mzML"));
        patterns.AddRange(args.Positional);
        List<string> mzmlFiles = CommandLineArgs.ResolveMzMLFiles(patterns, args.String("mzml-dir"));

        if (mzmlFiles.Count == 0)
        {
            Log.Error("No mzML files found. Use --mzml, --mzml-dir, or pass files as arguments.");
            return Program.ExitInputError;
        }

        string outputDirectory = args.String("output-dir") ?? ".";
        Directory.CreateDirectory(outputDirectory);

        string modelPath = args.String("model-path") ?? Path.Combine(outputDirectory, "mars_model.json");
        string reportPath = args.String("report") ?? Path.Combine(outputDirectory, "mars_qc_summary.txt");
        string? dumpMatchesPath = args.String("dump-matches");
        string? dumpPredictionsPath = args.String("dump-predictions");
        bool noHtmlReport = args.Flag("no-html-report");
        string htmlReportPath = args.String("html-report")
            ?? Path.Combine(outputDirectory, "mars_qc_report.html");
        bool keepDetail = dumpMatchesPath is not null || dumpPredictionsPath is not null || !noHtmlReport;

        // Resolved once and used for both the training histograms and the write, so the run
        // reports a single number rather than settling on one per stage.
        int threads = ThreadCount.Resolve(args, Log.Info, Log.Warn);

        var matchOptions = new MatchOptions
        {
            MzToleranceTh = args.Double("tolerance") ?? ResolutionMode.DefaultToleranceTh,
            TolerancePpm = args.Double("tolerance-ppm") ?? 0,
            MinIntensity = args.Double("min-intensity") ?? 500.0,
            MaxIsolationWindowWidth = args.Double("max-isolation-window"),
        };

        var calibrationOptions = new CalibrationOptions
        {
            NEstimators = args.Int("n-estimators") ?? 100,
            MaxDepth = args.Int("max-depth") ?? 6,
            LearningRate = args.Double("learning-rate") ?? 0.1,
            Seed = args.Int("seed") ?? 42,
            ValidationSplit = args.Double("validation-split") ?? 0.2,
            CvFolds = args.Int("cv-folds") ?? 5,
            CvByRun = args.Flag("cv-by-file"),
            Robust = ParseRobust(args.String("robust")),
            RobustSigma = args.Double("robust-sigma") ?? 3.0,
            MaxTrainingRows = args.Int("max-training-rows") ?? 0,
            MaxDegreeOfParallelism = threads,
        };

        var correctionOptions = new CorrectionOptions
        {
            MaxIsolationWindowWidth = matchOptions.MaxIsolationWindowWidth,
            PythonCompatibility = args.Flag("python-compat"),
            Monotonicity = ParseMonotonicity(args.String("on-reorder")),
        };

        int minTrainingRows = args.Int("min-training-rows") ?? 1000;
        bool noRecalibrate = args.Flag("no-recalibrate");

        // The anchor decides for itself whether a run needs a shift and declines on every
        // well-calibrated one, so these exist for the case where it is wrong rather than as
        // knobs to reach for: --mz-shift to say what the offset is when the scan cannot find
        // it, --no-anchor to reproduce a build that never had one.
        bool noAnchor = args.Flag("no-anchor");
        double? forcedShift = args.Double("mz-shift");
        string? temperatureDirectory = args.String("temperature-dir");



        // Resolved before any work: an output format this build cannot write, or one that
        // does not exist, should cost a second rather than a full training run.
        MarsOutputFormat outputFormat = CorrectedFileWriter.ResolveFormat(args);

        // Read before the check below rather than inside LoadLibrary, so that every option
        // this command understands has been seen by the time the check runs.
        var librarySource = LibrarySource.From(args);

        // Everything is read; refuse a typo now rather than after minutes of work, or worse,
        // after writing corrected files from a run that silently used a default.
        // Read here, used further down once the readers are open and can say what analyzer
        // they saw. RejectUnknown only knows an option is real because something asked for it,
        // so an option resolved later has to be touched before the check or it is reported as
        // a typo.
        ResolutionMode.Touch(args);

        args.RejectUnknown();

        Log.Info($"Found {mzmlFiles.Count} mzML file(s) to process");

        // Checked before any file is opened: otherwise the fit would refuse it only after
        // every spectrum had been matched, which can be minutes of work thrown away. MzCalibrator
        // keeps its own check for a cohort where only one file produces training rows.
        if (calibrationOptions.CvByRun && mzmlFiles.Count < 2)
        {
            Log.Error("--cv-by-file holds out one input file per fold, so it needs at least two input files.");
            return Program.ExitInputError;
        }
        var stopwatch = Stopwatch.StartNew();

        // ---- Library ----------------------------------------------------------------
        var runNames = new List<string>();
        foreach (string file in mzmlFiles) runNames.Add(Path.GetFileName(file));

        SpectralLibrary library = librarySource.Load(runNames, keepSequences: keepDetail, Log.Info);

        // ---- Pass 1: match fragments across every input file -------------------------
        var temperatureByFile = new Dictionary<string, TemperatureSet>(StringComparer.OrdinalIgnoreCase);

        // Opened once and held: a vendor reader keeps a handle on the file, and reopening it
        // per pass would pay the SDK's startup cost twice.
        var sourceByFile = new Dictionary<string, ISpectrumSource>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in mzmlFiles) sourceByFile[file] = SpectrumSources.Open(file);

        // The temperatures are the RF generator sensors of a linear ion trap, so they describe
        // the MS2 spectra only when the trap recorded them. Checked before any log is read, so
        // a cohort that cannot use them does not first report loading them. A .raw file's come
        // from its own status log; an mzML's, which carries no status log, from
        // --temperature-dir.
        var filesWithTemperature = new Dictionary<MarsFeature, int>();
        if (!TemperaturesDoNotApply(mzmlFiles, f => sourceByFile[f].Analyzer, warn: temperatureDirectory is not null))
        {
            foreach (string file in mzmlFiles)
            {
                if (TemperaturesFor(sourceByFile[file], temperatureDirectory) is not TemperatureSet temperatures)
                    continue;

                temperatureByFile[file] = temperatures;
                foreach (MarsFeature feature in temperatures.Features)
                {
                    filesWithTemperature[feature] = filesWithTemperature.GetValueOrDefault(feature) + 1;
                }
            }
        }

        // Probed on every file, not just the first. One run in a cohort can record a varying
        // injection time where another does not, and the feature group is worth having if any
        // of them carries the information - a run without it contributes a constant column
        // for its own rows, which costs nothing.
        InjectionTimeUse injectionTimeUse = InjectionTimeUse.Absent;
        foreach (string file in mzmlFiles)
        {
            InjectionTimeUse use = ProbeInjectionTime(sourceByFile[file]);

            // One run recording a varying time settles it; there is nothing a later file can
            // say that would turn the feature group back off.
            if (use == InjectionTimeUse.Varying)
            {
                injectionTimeUse = use;
                break;
            }

            if (injectionTimeUse == InjectionTimeUse.Absent) injectionTimeUse = use;
        }

        ReportInjectionTime(injectionTimeUse);

        // Decided once the readers are open, from what they say their MS2 analyzer is. The
        // readers know their own formats; asking the file again from here would mean parsing
        // a .raw as if it were mzML, which is how this used to fall back to a trap tolerance
        // on Astral data without anyone noticing.
        MassAnalyzerClass analyzer = sourceByFile[mzmlFiles[0]].Analyzer;

        if (FirstAnalyzerDisagreement(mzmlFiles, f => sourceByFile[f].Analyzer, analyzer) is string odd)
        {
            Log.Warn(
                $"{Path.GetFileName(odd)} was recorded on a {Describe(sourceByFile[odd].Analyzer)} " +
                $"analyzer, but the fragment tolerance is being set from a {Describe(analyzer)} one. " +
                "One tolerance is used for the whole cohort; calibrate the instruments separately, " +
                "or set --resolution to choose deliberately.");
        }

        ResolutionMode resolution = ResolutionMode.Resolve(args, analyzer, matchOptions, Log.Info);

        HashSet<MarsFeature> temperatureFeatures = TemperaturesInEveryFile(filesWithTemperature, mzmlFiles.Count);
        MarsFeature[] collect = FragmentMatcher.CollectedFeatures(injectionTimeUse, temperatureFeatures);
        var table = new MatchTable(collect, keepDetail: keepDetail);
        var matcher = new FragmentMatcher(library, matchOptions);
        var shiftByFile = new Dictionary<string, double>(mzmlFiles.Count);
        var placementByFile = new Dictionary<string, WindowPlacement>(mzmlFiles.Count);
        var rowsByFile = new List<int>(mzmlFiles.Count);

        foreach (string file in mzmlFiles)
        {
            Log.Info($"Matching: {Path.GetFileName(file)}");
            ISpectrumSource source = sourceByFile[file];
            temperatureByFile.TryGetValue(file, out TemperatureSet? temperatures);

            double shift = ResolveShift(source, library, matchOptions, forcedShift, noAnchor);
            shiftByFile[file] = shift;

            int before = table.Count;
            long spectra = 0;
            foreach (SpectrumRecord spectrum in source.ReadSpectra(msLevel: 2))
            {
                matcher.MatchSpectrum(spectrum, temperatures, table, shift);
                spectra++;
            }

            Log.Info($"  {spectra:N0} MS2 spectra, {table.Count - before:N0} fragment matches");
            rowsByFile.Add(table.Count - before);
            placementByFile[file] =
                CheckPlacement(table, matchOptions, before, shift, Path.GetFileName(file));
        }

        WarnIfShiftsDisagree(shiftByFile, matchOptions);

        Log.Info($"Total matches: {table.Count:N0} from {matcher.Statistics.SpectraSeen:N0} spectra");
        CheckTolerance(table, matchOptions);
        Log.Info($"  unique library precursors matched: {matcher.Statistics.UniqueEntriesMatched:N0} " +
                 $"of {library.EntryCount:N0}");

        if (table.Count < minTrainingRows)
        {
            throw new InsufficientTrainingDataException(
                $"Only {table.Count:N0} fragment matches; at least {minTrainingRows:N0} are required. " +
                "Check that the library and the mzML files describe the same runs, and that the " +
                "tolerance is wide enough for the instrument.");
        }

        // Re-base acquisition time to the earliest matched spectrum, so the feature starts
        // near zero. The offset travels with the model and is subtracted again at
        // correction time; feeding raw Unix timestamps to a model trained on re-based ones
        // would push every inference row past the largest value it ever saw.
        double absoluteTimeOffset = 0;
        if (table.Has(MarsFeature.AbsoluteTime))
        {
            absoluteTimeOffset = table.MinOf(MarsFeature.AbsoluteTime);
            if (double.IsFinite(absoluteTimeOffset))
            {
                table.OffsetColumn(MarsFeature.AbsoluteTime, -absoluteTimeOffset);
                double span = table.MaxOf(MarsFeature.AbsoluteTime);
                Log.Info($"Acquisition time span: 0 to {span:F1} s ({span / 60:F1} min)");
            }
            else
            {
                absoluteTimeOffset = 0;
            }
        }

        if (dumpMatchesPath is not null)
        {
            MatchDumpWriter.Write(dumpMatchesPath, table, library);
            Log.Info($"Wrote {table.Count:N0} matches to {dumpMatchesPath}");
        }

        // ---- Train -------------------------------------------------------------------
        Log.Info("Training calibration model...");
        int[]? runOfRow = null;
        if (calibrationOptions.CvByRun)
        {
            runOfRow = new int[table.Count];
            int row = 0;
            for (int run = 0; run < rowsByFile.Count; run++)
            {
                for (int k = 0; k < rowsByFile[run]; k++) runOfRow[row++] = run;
            }
        }

        MzCalibrator calibrator = MzCalibrator.Fit(
            table, calibrationOptions, absoluteTimeOffset, Log.Info, runOfRow);
        TrainingStatistics stats = calibrator.Statistics!;

        // Under cross-validation the validation figures are the out-of-fold ones, and the
        // first of them is a median absolute deviation rather than a mean absolute error. The
        // reports name them the same way.
        if (calibrator.CrossValidation is null)
        {
            Log.Info($"  train MAE {stats.TrainMae:F4} Th, RMSE {stats.TrainRmse:F4} Th");
            if (stats.RowsValidation > 0)
                Log.Info($"  val   MAE {stats.ValidationMae:F4} Th, RMSE {stats.ValidationRmse:F4} Th");
        }
        else
        {
            Log.Info($"  on this data MAE {stats.TrainMae:F4} Th, RMSE {stats.TrainRmse:F4} Th");
            if (stats.RowsValidation > 0)
                Log.Info($"  out-of-fold  MAD {stats.ValidationMae:F4} Th, RMSE {stats.ValidationRmse:F4} Th");
        }
        Log.Info($"  delta m/z std {stats.Before.StdDev:F4} -> {stats.After.StdDev:F4} Th " +
                 $"({PercentReduction(stats.Before.StdDev, stats.After.StdDev):F1}% reduction)");
        Log.Info($"  delta m/z MAD {stats.Before.Mad:F4} -> {stats.After.Mad:F4} Th " +
                 $"({PercentReduction(stats.Before.Mad, stats.After.Mad):F1}% reduction)");

        if (dumpPredictionsPath is not null)
        {
            double[] predictions = calibrator.PredictAll(table);
            MatchDumpWriter.Write(dumpPredictionsPath, table, library, predictions);
            Log.Info($"Wrote {table.Count:N0} predictions to {dumpPredictionsPath}");
        }

        MarsModelIo.Save(calibrator, modelPath);
        Log.Info($"Saved model to {modelPath}");

        QcReport.Write(
            reportPath, calibrator, matcher.Statistics, mzmlFiles, matchOptions, placementByFile);
        Log.Info($"Wrote QC report to {reportPath}");

        if (!noHtmlReport)
        {
            QcHtmlReport.Write(
                htmlReportPath,
                BuildReportData(table, calibrator, mzmlFiles, rowsByFile, temperatureByFile),
                stats,
                matcher.Statistics,
                mzmlFiles,
                DescribeTolerance(matchOptions),
                MarsInfo.Version,
                uncorrected: null,
                resolution.ReportInPpm ? ErrorScale.Ppm : ErrorScale.Th,
                placementByFile);
            Log.Info($"Wrote QC figures to {htmlReportPath}");
        }

        // ---- Pass 2: write corrected files -------------------------------------------
        if (!noRecalibrate)
        {
            foreach (string file in mzmlFiles)
            {
                temperatureByFile.TryGetValue(file, out TemperatureSet? temperatures);
                CorrectedFileWriter.Write(
                    outputFormat,
                    sourceByFile[file],
                    CorrectedFileWriter.OutputPathFor(file, outputDirectory, outputFormat),
                    calibrator,
                    correctionOptions,
                    temperatures,
                    threads);
            }
        }

        foreach (ISpectrumSource source in sourceByFile.Values) source.Dispose();

        Log.Info($"Done in {stopwatch.Elapsed.TotalSeconds:F1} s. Output directory: {outputDirectory}");
        return Program.ExitSuccess;
    }


    /// <summary>
    /// Checks the matched error against the window it was matched in, once there is data to
    /// check with. Detection can come up empty - a vendor model pwiz does not recognise leaves
    /// no analyzer term at all - and this catches the consequence rather than the cause.
    /// </summary>
    internal static void CheckTolerance(MatchTable table, MatchOptions options)
    {
        if (table.Count == 0) return;

        ReadOnlySpan<double> delta = table.DeltaMz.Items.AsSpan(0, table.Count);
        double mad = MarsStatistics.Summarize(delta).Mad;

        double[] fragmentMz = table.Column(MarsFeature.FragmentMz).Items;
        var sample = new double[table.Count];
        Array.Copy(fragmentMz, sample, table.Count);
        Array.Sort(sample);
        double median = sample[sample.Length / 2];

        ResolutionMode.WarnIfToleranceLooksTooWide(options, mad, median, Log.Warn);
    }

    /// <summary>
    /// Checks where one run's matched errors sit inside the window they were matched in, and
    /// warns when that is not where a real fragment population would put them.
    /// </summary>
    /// <remarks>
    /// Per run rather than per cohort, for two reasons: each run is matched at its own coarse
    /// shift, so only its own rows share a window centre; and one bad run in a good cohort
    /// would otherwise be diluted into a pooled distribution that still looks healthy.
    /// </remarks>
    internal static WindowPlacement CheckPlacement(
        MatchTable table, MatchOptions options, int firstRow, double shift, string label)
    {
        int rows = table.Count - firstRow;
        if (rows <= 0) return WindowPlacement.Measure(ReadOnlySpan<double>.Empty, 0, shift);

        ReadOnlySpan<double> delta = table.DeltaMz.Items.AsSpan(firstRow, rows);

        // A ppm window is a different width in Th at every m/z, so each row is converted to
        // its own error in ppm and judged against the one window they then share. Judging
        // raw Th errors against a single representative width instead - the median of what
        // this run matched, which is what this did first - measures most of the cohort
        // against a window it was never matched in, and reads healthy on a distribution that
        // fills every row's window edge to edge.
        WindowPlacement placement = options.TolerancePpm > 0
            ? WindowPlacement.MeasurePpm(
                delta,
                table.Column(MarsFeature.FragmentMz).Items.AsSpan(firstRow, rows),
                options.TolerancePpm,
                shift)
            : WindowPlacement.Measure(delta, options.MzToleranceTh, shift);

        Log.Info($"  window placement: {placement.Describe()}");
        if (placement.Warning() is string warning) Log.Warn($"  {label}: {warning}");
        return placement;
    }

    /// <summary>
    /// The coarse m/z shift to match one run at: whatever was forced on the command line,
    /// else whatever <see cref="MonoisotopicAnchor"/> finds, else none.
    /// </summary>
    internal static double ResolveShift(
        ISpectrumSource source,
        SpectralLibrary library,
        MatchOptions matchOptions,
        double? forcedShift,
        bool noAnchor)
    {
        if (forcedShift is double forced)
        {
            Log.Info($"  m/z anchor: using --mz-shift {forced:+0.000;-0.000} Th");
            return forced;
        }

        if (noAnchor) return 0;

        AnchorResult result = MonoisotopicAnchor.Estimate(source, library, matchOptions);

        // Silent on the two outcomes that mean "nothing for the anchor to do": a ppm
        // tolerance, which it does not anchor (the MonoisotopicAnchor remarks describe the
        // one isotope case that leaves uncaught), and an offset the window already covers.
        // The run log is long enough without a line per file saying that a step was skipped.
        if (result.Outcome is AnchorOutcome.Applied or AnchorOutcome.TooFewTargets or AnchorOutcome.NoClearOffset)
        {
            Log.Info(MonoisotopicAnchor.Describe(result, matchOptions));
        }

        if (result.EntriesWithoutRtWindowSkipped > 0)
        {
            Log.Info(
                $"  m/z anchor: left out {result.EntriesWithoutRtWindowSkipped:N0} library entries "
                + "with no RT window, which would be sampled before anything elutes");
        }

        if (result.Outcome == AnchorOutcome.NoClearOffset)
        {
            Log.Warn(
                "  the m/z anchor found no offset that stands clear of the background, so this run "
                + "is matched unshifted. If the window placement check below flags it, set "
                + "--mz-shift to the offset you expect.");
        }

        if (result.Outcome == AnchorOutcome.TooFewTargets)
        {
            Log.Warn(
                "  the m/z anchor could not sample enough fragment peaks to tell whether this "
                + "run's peaks are where the library puts them. If the matches below look thin, "
                + "suspect the instrument's calibration before the library.");
        }

        return result.ShiftTh;
    }

    /// <summary>
    /// Warns when the runs in a cohort needed materially different shifts.
    /// </summary>
    /// <remarks>
    /// Each run is matched at its own shift, which is right: the window has to go where that
    /// run's peaks are. But one model is trained for the whole cohort and has no feature
    /// saying which file a row came from, so it can only carry a per-run offset through
    /// whatever else separates the runs - acquisition time, or precursor range in a GPF
    /// cohort. That works for the files it was trained on and is a guess for any other.
    /// </remarks>
    internal static void WarnIfShiftsDisagree(
        IReadOnlyDictionary<string, double> shiftByFile, MatchOptions options)
    {
        if (shiftByFile.Count < 2) return;

        double low = double.MaxValue, high = double.MinValue;
        foreach (double shift in shiftByFile.Values)
        {
            low = Math.Min(low, shift);
            high = Math.Max(high, shift);
        }

        double spread = high - low;
        if (spread <= 0.5 * options.MzToleranceTh) return;

        Log.Warn(
            $"  WARNING: the runs in this cohort needed m/z shifts spanning {spread:0.###} Th "
            + $"({low:+0.000;-0.000} to {high:+0.000;-0.000}). Each was matched at its own, so the "
            + "training rows are right, but one model is fitted to the whole cohort and nothing in "
            + "it says which run a peak came from. Calibrate these runs separately unless something "
            + "else already separates them.");
    }
    /// <summary>
    /// Whether ion injection time is worth using as a feature.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Presence is not enough - it also has to vary. A trap sets injection time per spectrum
    /// from its automatic gain control, so it carries real information about how full the trap
    /// was. A Bruker or Sciex TOF accumulates for a fixed time, so the value is the same on
    /// every spectrum: <c>injection_time</c> is then a constant, which a tree can never split
    /// on, and <c>tic_injection_time</c> is TIC times that constant, which is
    /// <c>log_tic</c> rescaled. Two features carrying nothing, one of them a duplicate that
    /// splits permutation importance with the feature it duplicates.
    /// </para>
    /// <para>
    /// Sampled over the head of the run, which is enough to answer whether the run records an
    /// injection time at all - a format that carries none carries none anywhere. It is not
    /// enough to answer whether the value varies, and is no longer used for that: see
    /// <see cref="ReportInjectionTime"/>.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The first file in a cohort not recorded on the same kind of analyzer as the rest, or
    /// null when they agree.
    /// </summary>
    /// <remarks>
    /// One tolerance is chosen for the whole cohort, so a folder holding both trap and
    /// high-resolution runs gets one of them matched at the wrong width. That is the quiet
    /// failure: matching Astral data at a trap tolerance opens a window hundreds of ppm wide,
    /// fills it with wrong assignments, and reports a full model trained on them. It warrants
    /// a warning rather than a refusal, because --resolution can be set deliberately and a
    /// mixed cohort is the user's call to make.
    ///
    /// A file whose analyzer could not be read is not a disagreement. It says nothing, and
    /// nothing is not a contradiction - it already falls back to the default tolerance.
    /// </remarks>
    internal static string? FirstAnalyzerDisagreement(
        IReadOnlyList<string> files,
        Func<string, MassAnalyzerClass> analyzerOf,
        MassAnalyzerClass chosen)
    {
        if (chosen == MassAnalyzerClass.Unknown) return null;

        foreach (string file in files)
        {
            MassAnalyzerClass other = analyzerOf(file);
            if (other != chosen && other != MassAnalyzerClass.Unknown) return file;
        }

        return null;
    }

    private static string Describe(MassAnalyzerClass analyzer) => analyzer switch
    {
        MassAnalyzerClass.HighResolution => "high-resolution",
        MassAnalyzerClass.UnitResolution => "unit-resolution",
        _ => "unrecognized",
    };

    /// <summary>
    /// True, with a warning, when any file's MS2 spectra were recorded by something other
    /// than a linear ion trap. The temperature features are the trap's RF generator sensors,
    /// so they belong only to ion trap MS2. The Orbitrap and Astral analyzers are
    /// temperature-regulated and the instrument may already correct for what is left; on test
    /// runs neither their own sensors nor the trap's lowered the leave-one-file-out error.
    /// </summary>
    /// <param name="files">The input files.</param>
    /// <param name="analyzerOf">The MS2 analyzer of each.</param>
    /// <param name="warn">
    /// Whether to say so. Only when the user passed --temperature-dir: an Orbitrap or Astral
    /// .raw has no RF generator sensors in its status log to begin with, so there is nothing
    /// to warn about unless temperatures were asked for.
    /// </param>
    internal static bool TemperaturesDoNotApply(
        IReadOnlyList<string> files, Func<string, MassAnalyzerClass> analyzerOf, bool warn = true)
    {
        if (FirstHighResolutionFile(files, analyzerOf) is not string notTrap) return false;

        if (warn)
        {
            Log.Warn(
                $"{Path.GetFileName(notTrap)} records its MS2 spectra with a high-resolution analyzer, " +
                "so --temperature-dir is ignored. The temperature features are the linear ion trap's " +
                "RF generator sensors and are used only for ion trap MS2 data; Orbitrap and Astral " +
                "analyzers regulate their own temperature, and on test runs neither their sensors " +
                "nor the trap's lowered the error.");
        }

        return true;
    }

    /// <summary>
    /// A run's RF generator temperatures: a vendor file's from its own status log, an mzML's
    /// from the CSVs in <paramref name="temperatureDirectory"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A Thermo <c>.raw</c> records the sensors in its status log, so it needs no exported
    /// CSVs and is never matched to one, even when its log lacks a sensor or cannot be read.
    /// The log is the instrument's own record of the run; a CSV beside it can only be a copy
    /// of it or a mismatch, and taking a stale one would choose the full model on readings
    /// that do not belong to the run, where the fallback is the honest answer.
    /// </para>
    /// <para>
    /// A vendor file therefore always gets a set, empty when its log held none of the sensors.
    /// An mzML carries no status log, so the directory is its only source, and it gets null
    /// when there is no directory: a caller can tell "nothing could be read" from "a log was
    /// read and held none of the sensors".
    /// </para>
    /// <para>
    /// A status log that cannot be read is warned about and treated as holding no sensors
    /// rather than failing the run: the temperatures are optional features, and the fallback
    /// model exists for exactly a run without them.
    /// </para>
    /// </remarks>
    internal static TemperatureSet? TemperaturesFor(ISpectrumSource source, string? temperatureDirectory)
    {
        string name = Path.GetFileName(source.Path);
        if (SpectrumSources.IsNative(source.Path))
        {
            return temperatureDirectory is null
                ? null
                : TemperatureCsvReader.Find(source.Path, temperatureDirectory, Log.Info);
        }

        TemperatureSet? fromFile;
        try
        {
            fromFile = source.ReadTemperatures();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"Could not read the status log of {name}, so its RF temperatures are missing: {ex.Message}");
            fromFile = null;
        }

        if (temperatureDirectory is not null)
            Log.Debug($"  --temperature-dir is not used for {name}: it is read for mzML input only");

        if (fromFile is null or { IsEmpty: true }) return new TemperatureSet();

        Log.Info($"Read {DescribeTemperatures(fromFile)} from the status log of {name}");
        return fromFile;
    }

    /// <summary>"RFA1, RFA2 temperatures (767 readings)", for the log.</summary>
    private static string DescribeTemperatures(TemperatureSet set)
    {
        var names = new List<string>();
        int readings = 0;
        foreach (MarsFeature feature in MarsFeatures.TemperatureFeatures)
        {
            if (set.Get(feature) is not TemperatureData trace) continue;
            names.Add(MarsFeatures.TemperatureSourceOf(feature)!);
            readings = Math.Max(readings, trace.Count);
        }

        names.Sort(StringComparer.Ordinal);
        return $"{string.Join(", ", names)} temperatures ({readings:N0} readings)";
    }

    /// <summary>
    /// The first file whose MS2 spectra were recorded by a high-resolution analyzer, or null
    /// when every file is ion trap or unknown. Unknown is let through: a file that does not say
    /// is more likely an older trap conversion than an Orbitrap, and the user chose to pass
    /// the temperatures.
    /// </summary>
    internal static string? FirstHighResolutionFile(
        IReadOnlyList<string> files, Func<string, MassAnalyzerClass> analyzerOf)
    {
        foreach (string file in files)
        {
            if (analyzerOf(file) == MassAnalyzerClass.HighResolution) return file;
        }

        return null;
    }

    /// <summary>
    /// The temperature features every input file has a log for. A feature only some files
    /// can supply is left out rather than used: training drops a row with a missing feature,
    /// so the files without the log would be dropped whole, and the model would then be
    /// fitted to only part of the cohort it is meant to correct.
    /// </summary>
    internal static HashSet<MarsFeature> TemperaturesInEveryFile(
        IReadOnlyDictionary<MarsFeature, int> filesWithTemperature, int fileCount)
    {
        var usable = new HashSet<MarsFeature>();
        foreach (MarsFeature feature in MarsFeatures.TemperatureFeatures)
        {
            int count = filesWithTemperature.GetValueOrDefault(feature);
            if (count == 0) continue;
            if (count == fileCount)
            {
                usable.Add(feature);
                continue;
            }

            Log.Warn(
                $"{MarsFeatures.TemperatureSourceOf(feature)} temperature logs were found for {count} of " +
                $"{fileCount} files, so {MarsFeatures.NameOf(feature)} is not used. A feature has to be " +
                "known for every file the model is fitted to.");
        }

        return usable;
    }

    internal static InjectionTimeUse ProbeInjectionTime(ISpectrumSource source)
    {
        const int sample = 500;

        // Loose enough to absorb float representation, orders of magnitude tighter than any
        // real gain control. A trap's injection times differ by whole milliseconds.
        const double constantWithin = 1e-6;

        int seen = 0;
        int withValue = 0;
        double low = double.MaxValue;
        double high = double.MinValue;

        foreach (SpectrumRecord spectrum in source.ReadSpectra(msLevel: 2))
        {
            if (spectrum.InjectionTime is double injection)
            {
                withValue++;
                low = Math.Min(low, injection);
                high = Math.Max(high, injection);
            }

            if (++seen >= sample) break;
        }

        if (withValue == 0) return InjectionTimeUse.Absent;

        double scale = Math.Abs(high) > 0 ? Math.Abs(high) : 1.0;
        return (high - low) / scale > constantWithin
            ? InjectionTimeUse.Varying
            : InjectionTimeUse.Constant;
    }

    /// <summary>
    /// Reports what the probe found. Only the absent case is acted on here.
    /// </summary>
    /// <remarks>
    /// Whether the injection time <em>varies</em> is not decided from this. The probe reads the
    /// head of the run, and an ion trap holds its injection time at the method's ceiling until
    /// the trap fills - which on a gradient is the whole void volume, tens of thousands of
    /// spectra. Every Stellar run tested reads as constant over its first few hundred MS2 and
    /// varies later, one of them across two thirds of its spectra. That call belongs where the
    /// whole column is available, which is
    /// <see cref="MzCalibrator"/>'s feature selection, and it is made there.
    /// </remarks>
    internal static InjectionTimeUse ReportInjectionTime(InjectionTimeUse use)
    {
        if (use == InjectionTimeUse.Absent)
        {
            Log.Warn("No ion injection time in this run; the ion-population features are off. "
                     + "They count the ions in a window, and without an injection time there "
                     + "is nothing to turn a rate into a count with.");
        }

        return use;
    }

    private static RobustFit ParseRobust(string? value) => value?.ToLowerInvariant() switch
    {
        null or "trim" => RobustFit.Trim,
        "huber" => RobustFit.Huber,
        "none" => RobustFit.None,
        _ => throw new FormatException($"--robust expects huber, trim or none, got '{value}'."),
    };

    private static MonotonicityPolicy ParseMonotonicity(string? value) => value?.ToLowerInvariant() switch
    {
        null or "clamp" => MonotonicityPolicy.ClampAscending,
        "revert" => MonotonicityPolicy.RevertSpectrum,
        "allow" => MonotonicityPolicy.Allow,
        _ => throw new FormatException($"--on-reorder expects clamp, revert or allow, got '{value}'."),
    };

    internal static double PercentReduction(double before, double after) =>
        before > 0 ? (before - after) / before * 100.0 : 0.0;

    /// <summary>
    /// Collects the per-row values the figures are drawn from.
    /// </summary>
    /// <remarks>
    /// The arrays are handed over rather than copied: the match table's backing store is
    /// already column-major in exactly the layout the charts want, and a cohort can carry
    /// millions of rows. <see cref="GrowableArray{T}.Items"/> can be longer than the row
    /// count, so every span is bounded by <c>table.Count</c>.
    /// </remarks>
    private static QcHtmlReport.Data BuildReportData(
        MatchTable table, MzCalibrator calibrator, IReadOnlyList<string> files,
        IReadOnlyList<int> rowsByFile, IReadOnlyDictionary<string, TemperatureSet> temperatureByFile)
    {
        int rows = table.Count;
        double[] before = table.DeltaMz.Items[..rows];

        double[] predictions = calibrator.PredictAll(table);
        var after = new double[rows];
        for (int i = 0; i < rows; i++) after[i] = before[i] - predictions[i];

        var features = new List<(string Name, double[] Values)>(calibrator.Features.Count);
        foreach (MarsFeature feature in calibrator.Features.Features)
            features.Add((MarsFeatures.NameOf(feature), table.Column(feature).Items[..rows]));

        var importanceNames = new List<string>(calibrator.Features.Count);
        foreach (MarsFeature feature in calibrator.Features.Features)
            importanceNames.Add(MarsFeatures.NameOf(feature));

        return new QcHtmlReport.Data
        {
            ErrorBefore = before,
            ErrorAfter = after,
            RetentionTime = table.RetentionTime is null ? Array.Empty<double>() : table.RetentionTime.Items[..rows],
            FragmentMz = table.Has(MarsFeature.FragmentMz)
                ? table.Column(MarsFeature.FragmentMz).Items[..rows]
                : Array.Empty<double>(),
            Features = features,
            ImportanceNames = importanceNames,
            Importance = calibrator.Statistics?.PermutationImportance ?? Array.Empty<double>(),
            CrossValidation = calibrator.CrossValidation,
            RunNames = RunNames(files),
            RowsPerRun = rowsByFile,
            Temperatures = TemperatureTraces(files, temperatureByFile),
        };
    }

    internal static List<string> RunNames(IReadOnlyList<string> files)
    {
        var names = new List<string>(files.Count);
        foreach (string file in files) names.Add(Path.GetFileName(file));
        return names;
    }

    /// <summary>
    /// Every temperature trace that was loaded, grouped by feature, with the input file it
    /// belongs to - including a sensor left out of the model because some file lacked it, as
    /// the report is about the instrument as much as about the model.
    /// </summary>
    internal static List<(string Name, IReadOnlyList<(int Run, TemperatureData Trace)> Traces)> TemperatureTraces(
        IReadOnlyList<string> files, IReadOnlyDictionary<string, TemperatureSet> temperatureByFile)
    {
        var result = new List<(string, IReadOnlyList<(int, TemperatureData)>)>();
        foreach (MarsFeature feature in MarsFeatures.TemperatureFeatures)
        {
            var traces = new List<(int, TemperatureData)>();
            for (int run = 0; run < files.Count; run++)
            {
                if (temperatureByFile.TryGetValue(files[run], out TemperatureSet? set)
                    && set.Get(feature) is TemperatureData trace && trace.Count > 0)
                {
                    traces.Add((run, trace));
                }
            }

            if (traces.Count > 0) result.Add((MarsFeatures.NameOf(feature), traces));
        }

        return result;
    }

    private static string DescribeTolerance(MatchOptions options) =>
        options.TolerancePpm > 0
            ? $"{options.TolerancePpm:0.##} ppm"
            : $"{options.MzToleranceTh:0.###} Th";

    private static void PrintHelp()
    {
        Console.Error.WriteLine("""
            Usage: mars calibrate [options] [<file.mzML> ...]

            Learns an m/z calibration from spectral library matches and writes recalibrated
            mzML files named {input}-mars.mzML.

            Input:
                  --mzml <path>          mzML file or glob (repeatable)
                  --mzml-dir <dir>       Directory of mzML files
                  --prism-report <path>  Skyline PRISM report, .csv or .parquet
                                         (theoretical Product Mz). The report Skyline
                                         exports for PRISM to read, not anything PRISM
                                         writes. --prism-csv also accepted
                  --library <path>       .blib, DIA-NN library parquet
                                         (lib.parquet or report-lib.parquet),
                                         or a Skyline
                                         PRISM report
                  --diann-report <path>  DIA-NN report.parquet, for per-run RT windows
                  --temperature-dir <d>  For mzML input: directory of RFA1-/RFA2-/
                                         RFC1-/RFC2- temperature CSVs. A .raw file
                                         reads them from its own status log.
                                         Ion trap MS2 only.

            Matching:
                  --output-format <fmt>  mzML (default), mzXML, mzMLb or mgf. mzML is
                                         written by splicing the input; the rest are
                                         built through pwiz
                  --resolution <mode>    unit, hram or auto (default auto: read the mass
                                         analyzer from the mzML and pick the tolerance
                                         and the QC report's units to match)
                  --tolerance <Th>       Fragment tolerance in Th (default 0.3)
                  --tolerance-ppm <ppm>  Fragment tolerance in ppm; overrides --tolerance
                  --min-intensity <n>    Minimum peak intensity to match (default 500)
                  --max-isolation-window <Th>
                                         Skip spectra with wider isolation windows
                  --mz-shift <Th>        Match at this coarse m/z offset instead of
                                         finding it (skips the monoisotopic anchor)
                  --no-anchor            Do not look for a coarse m/z offset at all
                  --rt-window <min>      RT half-window for blib entries (default 0.083)
                  --no-dedupe-library    Keep transitions repeated across replicates

            Model:
                  --n-estimators <n>     Boosting rounds (default 100)
                  --max-depth <n>        Tree depth (default 6)
                  --learning-rate <x>    Shrinkage (default 0.1)
                  --robust <mode>        Second pass over rows the first could not explain,
                                         usually mismatched peaks whose delta is not a mass
                                         error at all: trim (default) drops them, huber
                                         holds them down in proportion to how implausible
                                         they are, none fits once
                  --robust-sigma <x>     Residual threshold for --robust, in robust sigma
                                         (default 3). 0 disables the second pass
                  --cv-folds <n>         Cross-validation folds, split by peptide
                                         (default 5). Does not change what gets applied:
                                         the correction model is fitted to all rows either
                                         way. The folds estimate what the same correction
                                         would achieve on data it was not fitted to, which
                                         is reported alongside. 0 skips them
                  --cv-by-file           Cross-validate one input file at a time instead:
                                         each fold is scored on a file the model never
                                         saw, which is what mars apply faces on a new
                                         run. Needs at least two files; replaces
                                         --cv-folds
                  --validation-split <x> Held-out fraction for --cv-folds 0 (default 0.2)
                  --max-training-rows <n>
                                         Cap training rows by even stride (default no cap)
                  --min-training-rows <n>
                                         Refuse to fit below this many matches (default 1000)
                  --seed <n>             Random seed (default 42)

            Output:
                  --output-dir <dir>     Output directory (default .)
                  --model-path <path>    Where to save the model
                  --report <path>        Where to write the QC summary
                  --html-report <path>   Where to write the QC figures (default
                                         mars_qc_report.html in the output directory).
                                         One self-contained file, safe to email
                  --no-html-report       Skip the figures and write only the text summary
                  --dump-matches <path>  Write every matched fragment to CSV, one row per
                                         match, with all computed features. Diagnostic;
                                         a large cohort produces millions of rows
                  --dump-predictions <path>
                                         As --dump-matches, plus the model's predicted
                                         correction and the residual, written after
                                         training
                  --no-recalibrate       Train and report only; write no mzML
                  --on-reorder <mode>    clamp (default), revert, or allow, when a
                                         correction would break ascending m/z order
                  --python-compat        Reproduce two known inconsistencies in the Python
                                         implementation, for A/B comparison
                  --threads <n|auto>     Worker threads (default: auto, one per
                                         logical processor)
              -v, --verbose              Verbose output
            """);
    }
}

/// <summary>Adapts the calibrator to the writer's per-worker transform contract.</summary>
internal sealed class CalibratingTransform : IMzTransform
{
    private readonly SpectrumCorrector _corrector;
    private readonly TemperatureSet? _temperatures;
    private readonly CorrectionWorkspace _workspace = new();

    public CalibratingTransform(MzCalibrator calibrator, CorrectionOptions options, TemperatureSet? temperatures)
    {
        _corrector = new SpectrumCorrector(calibrator, options);
        _temperatures = temperatures;
    }

    public MzTransformResult Transform(SpectrumRecord spectrum, Span<double> corrected)
    {
        SpectrumCorrectionResult result = _corrector.Correct(spectrum, _temperatures, _workspace, corrected);
        return new MzTransformResult
        {
            Rewrite = result.Corrected,
            MonotonicityFixes = result.MonotonicityFixes,
            Reverted = result.Reverted,
        };
    }
}
