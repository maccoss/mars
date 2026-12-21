// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.IO;
using MARS.IO;
using Pwiz.Data.Common.Cv;
using Pwiz.Data.MsData;
using Pwiz.Data.MsData.Encoding;
using Pwiz.Data.MsData.Processing;
using Pwiz.Data.MsData.Readers;
using Pwiz.Data.MsData.Spectra;

namespace MARS.Pwiz;

/// <summary>
/// The pwiz side of a write: read, wrap with MARS's correction, serialize.
/// </summary>
/// <remarks>
/// Compiled only when a pwiz-sharp checkout was available. Everything that has to exist
/// unconditionally lives in <see cref="PwizOutput"/>.
/// </remarks>
internal static class PwizWriteBackend
{
    /// <summary>Same reason as <c>PwizSpectrumSource</c>'s: registration should not be a thing
    /// a caller can forget.</summary>
    static PwizWriteBackend() => VendorReaders.EnsureRegistered();

    public static PwizWriteResult Write(PwizWriteRequest request)
    {
        PwizOutput.RequireUsableIndex(request.InputPath);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(request.OutputPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using var msd = new MSData();
        // Combined the same way the reader does, so that what is written matches what was
        // matched and modelled. Reading a frame one way and writing it another would put
        // corrections on spectra the model never saw.
        ReaderList.Default.Read(
            request.InputPath, msd, new ReaderConfig
            {
                CombineIonMobilitySpectra = true,

                // Applies to an mzML input, whose arrays have to be inflated. Order and values
                // do not depend on it.
                //
                // These workers and the scoring threads each get the whole count, which looks
                // like twice what was asked for. It is not, in practice: the writer encodes on
                // one thread and paces both. On a 12,480-spectrum Stellar mzML with 12 logical
                // processors, --threads 4 peaked at 4.2 cores in any quarter second (under 3
                // for 95% of the run) and --threads 12 at 5.7. Dividing the count between them
                // instead made --threads 4 take 40-48 s rather than 33 s, and gained nothing
                // at 12.
                MzmlDecodeThreads = request.Threads <= 0 ? Environment.ProcessorCount : request.Threads,
            });

        if (msd.Run.SpectrumList is null)
            throw new InvalidDataException($"No spectra in {request.InputPath}.");

        Provenance.DescribeSource(msd, request.InputPath);

        // Without a model nothing is corrected, so there is nothing of MARS's to record: pwiz
        // has already recorded that it read and wrote the file.
        DataProcessing? processing = request.Calibrator is null
            ? msd.Run.SpectrumList.DataProcessing
            : Provenance.Record(msd, request.InputPath, CentroidsProfile(msd.Run.SpectrumList));

        var mars = new MarsSpectrumList(
            msd.Run.SpectrumList,
            request.Calibrator,
            request.Options,
            request.AcquisitionStartTime,
            request.Temperatures,
            request.Threads,
            processing);

        msd.Run.SpectrumList = mars;

        var config = new WriteConfig
        {
            Format = FormatOf(request.Format),
            Indexed = true,
            EncoderConfig = EncoderFor(request.Encoding),
        };

        if (request.Format == MarsOutputFormat.MzML)
        {
            using FileStream file = File.Create(request.OutputPath, 1 << 20);
            using var output = new MzMLTrailerStream(file);
            MSDataFile.Write(msd, output, config);
            output.Complete();
        }
        else
        {
            // By path, because mzMLb is an HDF5 container and cannot be written to a stream.
            MSDataFile.Write(msd, request.OutputPath, config);
        }

        return new PwizWriteResult
        {
            SpectraSeen = mars.SpectraSeen,
            SpectraCorrected = mars.SpectraCorrected,
            MonotonicityFixes = mars.MonotonicityFixes,
            SpectraReverted = mars.SpectraReverted,
            OutputLength = new FileInfo(request.OutputPath).Length,
            ReaderTime = mars.ReaderTime,
            CorrectorTime = mars.CorrectorTime,
        };
    }

    /// <summary>How many spectra to look at when deciding whether a run has profile data.</summary>
    private const int ProfileProbe = 200;

    /// <summary>
    /// Whether <see cref="MarsSpectrumList"/> will have the vendor centroid any of this run.
    /// </summary>
    /// <remarks>
    /// Asked before the write, because the processing history goes in the header. A scan type
    /// is stored one way or the other for a whole acquisition, so the first couple of hundred
    /// spectra, which cover many cycles, stand for the rest.
    /// </remarks>
    private static bool CentroidsProfile(ISpectrumList spectra)
    {
        if (spectra is not IVendorCentroidingSpectrumList) return false;

        for (int i = 0; i < Math.Min(ProfileProbe, spectra.Count); i++)
        {
            if (spectra.GetSpectrum(i, getBinaryData: false).Params.HasCVParam(CVID.MS_profile_spectrum))
                return true;
        }

        return false;
    }

    private static WriteFormat FormatOf(MarsOutputFormat format) => format switch
    {
        MarsOutputFormat.MzML => WriteFormat.Mzml,
        MarsOutputFormat.MzXml => WriteFormat.MzXml,
        MarsOutputFormat.MzMLb => WriteFormat.MzMLb,
        MarsOutputFormat.Mgf => WriteFormat.Mgf,
        _ => throw new ArgumentOutOfRangeException(
            nameof(format), format, "No pwiz writer for this format."),
    };

    /// <summary>
    /// Builds an encoder that matches the input rather than taking pwiz's defaults.
    /// </summary>
    /// <remarks>
    /// The default is 64-bit uncompressed, which made a Stellar run 61% larger than its input
    /// before this was set. The base config carries the m/z encoding and the intensity array
    /// gets a per-array override, since the two commonly differ.
    /// </remarks>
    private static BinaryEncoderConfig EncoderFor(SpectrumEncoding encoding)
    {
        var config = new BinaryEncoderConfig
        {
            Precision = encoding.Mz.Bits64 ? BinaryPrecision.Bits64 : BinaryPrecision.Bits32,
            Compression = encoding.Mz.Zlib ? BinaryCompression.Zlib : BinaryCompression.None,
        };

        config.PrecisionOverrides[CVID.MS_intensity_array] =
            encoding.Intensity.Bits64 ? BinaryPrecision.Bits64 : BinaryPrecision.Bits32;
        config.CompressionOverrides[CVID.MS_intensity_array] =
            encoding.Intensity.Zlib ? BinaryCompression.Zlib : BinaryCompression.None;

        return config;
    }
}
