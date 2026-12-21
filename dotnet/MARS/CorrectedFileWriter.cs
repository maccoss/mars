// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.IO;
using MARS.Core;
using MARS.IO;
using MARS.Pwiz;

namespace MARS.Cli;

/// <summary>
/// Writes one corrected file, in whichever format was asked for.
/// </summary>
/// <remarks>
/// <para>
/// Every format is written by ProteoWizard's own writers, mzML included, so the format code is
/// the code its maintainers ship. MARS supplies the corrected m/z values and the record of
/// having corrected them; see <c>MARS.Pwiz.Provenance</c>.
/// </para>
/// <para>
/// Up to 26.7.0 an mzML made from an mzML came from a writer of MARS's own, which copied the
/// input and replaced the bytes that changed. It carried the input's header across as it was,
/// so nothing in the output said MARS had touched it. See docs/mzml-output.md.
/// </para>
/// </remarks>
internal static class CorrectedFileWriter
{
    public static void Write(
        MarsOutputFormat format,
        ISpectrumSource source,
        string outputPath,
        MzCalibrator calibrator,
        CorrectionOptions correctionOptions,
        TemperatureSet? temperatures,
        int threads)
    {
        Log.Info($"Writing: {Path.GetFileName(outputPath)}");

        PwizWriteResult written = PwizOutput.Write(new PwizWriteRequest
        {
            InputPath = source.Path,
            OutputPath = outputPath,
            Format = format,
            Calibrator = calibrator,
            Options = correctionOptions,
            AcquisitionStartTime = source.AcquisitionStartTime,
            Temperatures = temperatures,
            Threads = threads,

            // Match what the input used, when the input is an mzML that can be read for it.
            // pwiz's own default is 64-bit uncompressed, which makes the output substantially
            // larger than the file it came from. A vendor file has no encoding to copy, so it
            // takes the default, which is what msconvert would have written anyway.
            Encoding = SpectrumSources.IsNative(source.Path)
                ? MzMLEncoding.Sniff(source.Path)
                : SpectrumEncoding.Default,
        });

        Report(written.SpectraCorrected, written.SpectraSeen, written.OutputLength,
               written.MonotonicityFixes, correctionOptions);

        // Where the time went, so a slow conversion can be attributed rather than guessed at.
        // Everything not in these two is inside pwiz's encoder.
        Log.Debug($"  reader {written.ReaderTime.TotalSeconds:F1} s, "
                  + $"model {written.CorrectorTime.TotalSeconds:F1} s");

        if (written.SpectraReverted > 0)
        {
            Log.Warn($"  {written.SpectraReverted:N0} spectra were left uncorrected because the "
                     + "correction would have reordered their peaks");
        }
    }

    /// <summary>The output path for one input, in one format.</summary>
    public static string OutputPathFor(string inputFile, string outputDirectory, MarsOutputFormat format) =>
        Path.Combine(
            outputDirectory,
            Path.GetFileNameWithoutExtension(inputFile) + "-mars" + PwizOutput.Extension(format));

    /// <summary>
    /// Resolves --output-format, failing before any work rather than after.
    /// </summary>
    public static MarsOutputFormat ResolveFormat(CommandLineArgs args)
    {
        string? requested = args.String("output-format");
        if (!PwizOutput.TryParse(requested, out MarsOutputFormat format))
        {
            throw new FormatException(
                $"--output-format expects mzML, mzXML, mzMLb or mgf, got '{requested}'.");
        }

        if (PwizOutput.LossWarning(format) is string warning) Log.Warn(warning);
        return format;
    }

    private static void Report(
        long corrected, long seen, long bytes, long monotonicityFixes, CorrectionOptions options)
    {
        Log.Info($"  {corrected:N0} of {seen:N0} spectra corrected, {bytes:N0} bytes");
        if (monotonicityFixes > 0)
        {
            Log.Warn($"  {monotonicityFixes:N0} peaks would have broken ascending m/z order "
                     + $"and were adjusted ({options.Monotonicity})");
        }
    }
}
