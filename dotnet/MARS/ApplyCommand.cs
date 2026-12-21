// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// Ported from the apply command in mars/cli.py.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using MARS.Core;
using MARS.IO;
using MARS.Pwiz;

namespace MARS.Cli;

public static class ApplyCommand
{
    public static int Run(CommandLineArgs args)
    {
        if (args.Flag("help", "h"))
        {
            Console.Error.WriteLine("""
                Usage: mars apply --model <model.json> [options] [<file.mzML> ...]

                Applies a previously trained model to more files, without rematching or
                retraining.

                Options:
                      --model <path>         Trained model (required)
                      --mzml <path>          mzML file or glob (repeatable)
                      --mzml-dir <dir>       Directory of mzML files
                      --output-dir <dir>     Output directory (default .)
                      --temperature-dir <d>  For mzML input: directory of RFA1-/RFA2-/
                                             RFC1-/RFC2- temperature CSVs. A .raw file
                                             reads them from its own status log.
                                             Ion trap MS2 only.
                      --max-isolation-window <Th>
                                             Leave wider isolation windows uncorrected
                      --on-reorder <mode>    clamp (default), revert, or allow
                      --python-compat        Reproduce the Python inconsistencies
                      --threads <n|auto>     Worker threads (default: auto, one per
                                             logical processor)
                      --output-format <fmt>  mzML (default), mzXML, mzMLb or mgf
                      --validate             Check the index and checksum of each output
                  -v, --verbose              Verbose output
                """);
            return Program.ExitSuccess;
        }

        Log.Verbose = args.Flag("verbose", "v");

        string? modelPath = args.String("model");
        if (modelPath is null)
        {
            Log.Error("--model is required.");
            return Program.ExitInputError;
        }

        if (!File.Exists(modelPath))
        {
            Log.Error($"Model not found: {modelPath}");
            return Program.ExitInputError;
        }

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

        var correctionOptions = new CorrectionOptions
        {
            MaxIsolationWindowWidth = args.Double("max-isolation-window"),
            PythonCompatibility = args.Flag("python-compat"),
            Monotonicity = args.String("on-reorder")?.ToLowerInvariant() switch
            {
                null or "clamp" => MonotonicityPolicy.ClampAscending,
                "revert" => MonotonicityPolicy.RevertSpectrum,
                "allow" => MonotonicityPolicy.Allow,
                var other => throw new FormatException($"--on-reorder expects clamp, revert or allow, got '{other}'."),
            },
        };

        string? temperatureDirectory = args.String("temperature-dir");
        bool validate = args.Flag("validate");
        int threads = ThreadCount.Resolve(args, Log.Info, Log.Warn);

        // Resolved before any file is opened, so an unwritable format fails immediately.
        MarsOutputFormat outputFormat = CorrectedFileWriter.ResolveFormat(args);

        // Every option this command reads has been read by now, so a typo can be named rather
        // than silently ignored. RejectUnknown only knows an option is real because something
        // asked for it.
        args.RejectUnknown();
        PwizOutput.RequireAvailable(outputFormat);

        MzCalibrator calibrator = MarsModelIo.Load(modelPath);
        Log.Info($"Loaded model from {modelPath}");
        Log.Info($"  {calibrator.Features.Count} features: {string.Join(", ", calibrator.Features.Names())}");
        Log.Info($"  acquisition time offset: {calibrator.AbsoluteTimeOffset:F1} s");

        // A model trained with temperature features expects them at correction time. A run
        // missing any of them is corrected by the model's fallback, fitted without them. A
        // model saved before fallbacks existed has none, and then the missing feature is
        // substituted the way training substitutes one - the boosting implementation maps a
        // non-finite value to 0.0 - which is a temperature no training spectrum had.
        var wantedTemperatures = new List<MarsFeature>();
        foreach (MarsFeature feature in MarsFeatures.TemperatureFeatures)
        {
            if (calibrator.Features.Contains(feature)) wantedTemperatures.Add(feature);
        }

        bool modelWantsTemperature = wantedTemperatures.Count > 0;

        var stopwatch = Stopwatch.StartNew();
        var failures = 0;

        foreach (string file in mzmlFiles)
        {
            using ISpectrumSource source = SpectrumSources.Open(file);

            // The temperature features are the ion trap's sensors, as in calibrate. A run whose
            // MS2 was recorded elsewhere skips its temperatures and is corrected by the fallback model -
            // but only when the model has one. A model file saved before fallbacks existed may
            // have been fitted on Orbitrap or Astral MS2 with these temperatures, when calibrate
            // still allowed that. Withholding them would not switch it to anything better:
            // it would feed the full model 0 C for every sensor, which no training spectrum had.
            // Such a model keeps reading them, as it always did.
            bool trapMs2 = source.Analyzer != MassAnalyzerClass.HighResolution;
            bool readLogs = trapMs2 || calibrator.Fallback is null;
            if (!trapMs2 && modelWantsTemperature)
            {
                if (readLogs)
                {
                    Log.Info(
                        $"{Path.GetFileName(file)} records its MS2 spectra with a high-resolution analyzer, " +
                        "but this model file predates fallback models, so its temperatures are " +
                        "read as they were when it was trained.");
                }
                else
                {
                    Log.Warn(
                        $"{Path.GetFileName(file)} records its MS2 spectra with a high-resolution analyzer, " +
                        "so its temperatures are not used: the model's temperature features are the " +
                        "linear ion trap's RF sensors. This run is corrected with the model's fallback, " +
                        "fitted without them.");
                }
            }

            // From the file's own status log for a .raw, from --temperature-dir for an mzML.
            // Read only when the model uses them: a model without temperature features would
            // ignore them, and reading the status log is not free.
            TemperatureSet? temperatures = modelWantsTemperature && readLogs
                ? CalibrateCommand.TemperaturesFor(source, temperatureDirectory)
                : null;

            if (modelWantsTemperature && readLogs && temperatures is null)
            {
                // Only an mzML gets here: a .raw always yields a set, empty or not. mzML does
                // not carry the status log, so without --temperature-dir there is no source.
                Log.Warn(
                    $"The model uses the RF temperature features, but {Path.GetFileName(file)} is " +
                    "not a .raw file with its own status log and no --temperature-dir was given. " +
                    (calibrator.Fallback is not null
                        ? "This run is corrected with the model's fallback, fitted without them."
                        : "They are treated as missing for every spectrum in this run."));
            }

            // A set says which logs were actually found - an empty one means none. Asked per
            // generator, because a run can carry the RFA2 log and not the RFC2.
            if (temperatures is not null)
            {
                foreach (MarsFeature feature in wantedTemperatures)
                {
                    if (temperatures.Get(feature) is null)
                        WarnMissingLog(file, MarsFeatures.TemperatureSourceOf(feature)!, calibrator.Fallback is not null);
                }
            }

            MzCalibrator forRun = calibrator.For(temperatures);

            string outputFile = CorrectedFileWriter.OutputPathFor(file, outputDirectory, outputFormat);

            Log.Info($"Calibrating: {Path.GetFileName(file)} -> {Path.GetFileName(outputFile)}");
            CorrectedFileWriter.Write(
                outputFormat, source, outputFile, forRun, correctionOptions, temperatures, threads);

            if (!validate) continue;

            // The validator checks an mzML index and its SHA-1 footer, neither of which the
            // other formats have. Saying so beats silently reporting nothing.
            if (outputFormat != MarsOutputFormat.MzML)
            {
                Log.Info($"  --validate checks the mzML index and checksum; skipped for "
                         + $"{PwizOutput.Name(outputFormat)}");
                continue;
            }

            IndexValidationResult validation = MzMLValidator.Validate(outputFile);
            if (validation.IsValid)
            {
                Log.Info($"  index and checksum valid ({validation.SpectrumOffsets:N0} spectrum offsets)");
            }
            else
            {
                failures++;
                Log.Error($"  output validation FAILED for {Path.GetFileName(outputFile)}");
                foreach (string bad in validation.BadOffsets) Log.Error("    " + bad);
                if (validation.ChecksumPresent && !validation.ChecksumValid)
                    Log.Error($"    checksum {validation.RecordedChecksum} != {validation.ComputedChecksum}");
            }
        }

        Log.Info($"Done in {stopwatch.Elapsed.TotalSeconds:F1} s. Output directory: {outputDirectory}");
        return failures > 0 ? Program.ExitOutputValidationFailure : Program.ExitSuccess;
    }

    private static void WarnMissingLog(string file, string generator, bool hasFallback) =>
        Log.Warn(
            $"No {generator} temperature was found for {Path.GetFileName(file)} - in its status log, " +
            $"or for an mzML in --temperature-dir - but the model uses " +
            $"{generator.ToLowerInvariant()}_temp. " +
            (hasFallback
                ? "This run is corrected with the model's fallback, fitted without the temperature features."
                : "That feature will be treated as missing for every spectrum in this run."));
}
