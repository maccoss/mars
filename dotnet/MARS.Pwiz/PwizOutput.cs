// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using MARS.Core;
using MARS.IO;

namespace MARS.Pwiz;

/// <summary>An output format MARS can write.</summary>
public enum MarsOutputFormat
{
    /// <summary>Indexed mzML, through pwiz.</summary>
    MzML,

    /// <summary>mzXML 3.2, through pwiz.</summary>
    MzXml,

    /// <summary>mzMLb, mzML in an HDF5 container, through pwiz.</summary>
    MzMLb,

    /// <summary>Mascot Generic Format - MS/MS peak lists only - through pwiz.</summary>
    Mgf,
}

/// <summary>What a pwiz-backed write did.</summary>
public sealed class PwizWriteResult
{
    public long SpectraSeen { get; init; }

    public long SpectraCorrected { get; init; }

    public long MonotonicityFixes { get; init; }

    public long SpectraReverted { get; init; }

    public long OutputLength { get; init; }

    /// <summary>Time spent pulling spectra from the input.</summary>
    public System.TimeSpan ReaderTime { get; init; }

    /// <summary>Time spent applying the model.</summary>
    public System.TimeSpan CorrectorTime { get; init; }
}

/// <summary>
/// Everything one pwiz-backed write needs. Deliberately free of pwiz types so that
/// <c>MARS</c> can reference this assembly whether or not pwiz-sharp was available at build
/// time.
/// </summary>
public sealed class PwizWriteRequest
{
    public required string InputPath { get; init; }

    public required string OutputPath { get; init; }

    public required MarsOutputFormat Format { get; init; }

    /// <summary>The fitted model, or null to copy spectra through uncorrected.</summary>
    public MzCalibrator? Calibrator { get; init; }

    public CorrectionOptions Options { get; init; } = new();

    /// <summary>Run start as a Unix timestamp, for the absolute_time feature.</summary>
    public double? AcquisitionStartTime { get; init; }

    public TemperatureSet? Temperatures { get; init; }

    /// <summary>
    /// How to encode the binary arrays. Defaults to what msconvert writes; callers should
    /// pass <see cref="MzMLEncoding.Sniff"/> of the input so the output matches it.
    /// </summary>
    /// <remarks>
    /// pwiz's own default is 64-bit UNCOMPRESSED, which inflated a Stellar run by 61% before
    /// this was set deliberately. An output larger than it needs to be is a cost the user did
    /// not ask for.
    /// </remarks>
    public SpectrumEncoding Encoding { get; init; } = SpectrumEncoding.Default;

    /// <summary>
    /// Threads to score the model on. Zero or less means one per processor.
    /// </summary>
    /// <remarks>
    /// Scoring is where a conversion's time goes - 79% of one measured Astral write - and
    /// pwiz's writers pull spectra one at a time, so without this it all runs on one core.
    /// </remarks>
    public int Threads { get; init; }
}

/// <summary>
/// Writes MARS-corrected spectra, through pwiz.
/// </summary>
/// <remarks>
/// MARS is always built with pwiz. <see cref="Available"/> is false only where the code was
/// compiled without a checkout, as the cross-platform CI build does, and then
/// <see cref="Write"/> throws.
/// </remarks>
public static partial class PwizOutput
{
    /// <summary>Whether this build can write a corrected file at all.</summary>
    public static bool Available =>
#if MARS_NO_PWIZ
        false;
#else
        true;
#endif

    /// <summary>
    /// The formats this build can write. None without pwiz.
    /// </summary>
    /// <remarks>
    /// mzMLb is dropped on anything but x64: it is HDF5, and the native library that writes it
    /// is published for x64 alone. Listing it on arm64 would be a promise broken at the moment
    /// someone asked for it.
    /// </remarks>
    public static IReadOnlyList<MarsOutputFormat> Supported
    {
        get
        {
            if (!Available) return Array.Empty<MarsOutputFormat>();

            var formats = new List<MarsOutputFormat>
            {
                MarsOutputFormat.MzML,
                MarsOutputFormat.MzXml,
                MarsOutputFormat.Mgf,
            };

            if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.X64)
            {
                formats.Insert(2, MarsOutputFormat.MzMLb);
            }

            return formats;
        }
    }

    /// <summary>Parses a format name, case-insensitively. Returns false for anything else.</summary>
    public static bool TryParse(string? name, out MarsOutputFormat format)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case null or "" or "mzml": format = MarsOutputFormat.MzML; return true;
            case "mzxml": format = MarsOutputFormat.MzXml; return true;
            case "mzmlb": format = MarsOutputFormat.MzMLb; return true;
            case "mgf": format = MarsOutputFormat.Mgf; return true;
            default: format = MarsOutputFormat.MzML; return false;
        }
    }

    /// <summary>The file extension for a format, including the dot.</summary>
    public static string Extension(MarsOutputFormat format) => format switch
    {
        MarsOutputFormat.MzML => ".mzML",
        MarsOutputFormat.MzXml => ".mzXML",
        MarsOutputFormat.MzMLb => ".mzMLb",
        MarsOutputFormat.Mgf => ".mgf",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown output format."),
    };

    /// <summary>The name a user types for a format.</summary>
    public static string Name(MarsOutputFormat format) => format switch
    {
        MarsOutputFormat.MzML => "mzML",
        MarsOutputFormat.MzXml => "mzXML",
        MarsOutputFormat.MzMLb => "mzMLb",
        MarsOutputFormat.Mgf => "mgf",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown output format."),
    };

    /// <summary>
    /// Whether a format loses information relative to mzML, so callers can warn rather than
    /// let a user discover it downstream.
    /// </summary>
    public static string? LossWarning(MarsOutputFormat format) => format switch
    {
        // MGF carries MS2 peak lists and little else: no MS1, no chromatograms, and none of
        // the scan metadata MARS's own features are computed from. A corrected MGF cannot be
        // fed back to MARS.
        MarsOutputFormat.Mgf =>
            "mgf keeps MS2 peak lists only - no MS1 spectra, no chromatograms, and none of the "
            + "scan metadata MARS reads. The result cannot be re-calibrated or re-analysed by "
            + "MARS.",

        // mzXML predates most of the CV vocabulary and cannot express ion mobility or several
        // isolation-window terms.
        MarsOutputFormat.MzXml =>
            "mzXML cannot express everything mzML can - ion mobility and some isolation-window "
            + "terms have nowhere to go. Prefer mzML or mzMLb unless a downstream tool requires "
            + "mzXML.",

        _ => null,
    };

    /// <summary>
    /// Reads <paramref name="request"/>'s input, applies the model, and writes the result in
    /// the requested format.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// This build has no pwiz-sharp, or the format is one pwiz cannot write.
    /// </exception>
    public static PwizWriteResult Write(PwizWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        RequireAvailable(request.Format);

#if MARS_NO_PWIZ
        throw new NotSupportedException("unreachable: RequireAvailable throws first.");
#else
        return PwizWriteBackend.Write(request);
#endif
    }

    /// <summary>
    /// Throws when an mzML input's index points any spectrum somewhere other than that spectrum.
    /// </summary>
    /// <remarks>
    /// pwiz reads an indexed mzML through its index: it seeks to the recorded offset, parses
    /// what is there and gives it the id the index names. A wrong offset therefore puts one
    /// scan's peaks under another scan's id, and the write still succeeds. Files written by a
    /// tool that changed the spectra without rewriting the index have exactly this fault,
    /// MARS 0.1.0 to 0.1.2 among them. Checking costs a short read at each offset, about a
    /// second for a 1.5 GB run, and the checksum is not computed. An input without an index is
    /// read whole and needs no check, and anything but mzML is not read this way.
    /// </remarks>
    /// <exception cref="InvalidDataException">The index is wrong.</exception>
    public static void RequireUsableIndex(string inputPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        if (!inputPath.EndsWith(".mzML", StringComparison.OrdinalIgnoreCase)) return;

        IndexValidationResult index = MzMLValidator.Validate(inputPath, checkChecksum: false);
        if (!index.IsIndexed || index.BadOffsets.Count == 0) return;

        throw new InvalidDataException(
            $"The index of {Path.GetFileName(inputPath)} does not match its spectra: "
            + $"{index.BadOffsets.Count:N0} of {index.SpectrumOffsets + index.ChromatogramOffsets:N0} "
            + $"entries are wrong (first: {index.BadOffsets[0]}). MARS reads spectra through the "
            + "index, so it would write them under the wrong ids. Convert the vendor file to mzML "
            + "again, or calibrate the vendor file directly.");
    }

    /// <summary>
    /// Divides <c>--threads</c> between parsing an mzML input and scoring the model, so that
    /// the two together stay within it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// pwiz parses an indexed mzML ahead of the writer on worker threads of its own, while MARS
    /// scores the model on its own threads. Giving each the whole count ran up to twice what
    /// the user asked for. One decode thread means no workers: each spectrum is parsed on the
    /// thread that asks for it, between batches, so it adds nothing to the count.
    /// </para>
    /// <para>
    /// Scoring is most of a write's time, so it gets most of the threads. Parsing gets a
    /// quarter, at least 2 once there are 4 to share and at most 8, where pwiz measured no
    /// further gain. Below 4 there are no workers. A vendor input is not parsed this way, so
    /// scoring gets every thread.
    /// </para>
    /// </remarks>
    /// <param name="threads">The user's count. Zero or less means one per processor.</param>
    /// <param name="mzmlInput">Whether the input is an mzML, which pwiz parses ahead.</param>
    public static (int Decode, int Score) SplitThreads(int threads, bool mzmlInput)
    {
        int total = threads <= 0 ? Environment.ProcessorCount : threads;
        if (!mzmlInput || total < 4) return (1, total);

        int decode = Math.Clamp(total / 4, 2, 8);
        return (decode, total - decode);
    }

    /// <summary>Throws when this build has no writer, saying how to get one.</summary>
    /// <exception cref="NotSupportedException">This build was compiled without pwiz.</exception>
    public static void RequireAvailable(MarsOutputFormat format)
    {
        if (Available) return;

        throw new NotSupportedException(
            $"This build of MARS cannot write {Name(format)}: it was built without ProteoWizard. "
            + "Rebuild with -p:PwizDir=<path>/pwiz -p:IAgreeToVendorLicenses=true.");
    }
}
