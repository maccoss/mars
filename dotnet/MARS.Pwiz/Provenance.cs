// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml;
using MARS.Core;
using Pwiz.Data.Common.Cv;
using Pwiz.Data.Common.Params;
using Pwiz.Data.MsData;
using Pwiz.Data.MsData.Instruments;
using Pwiz.Data.MsData.Processing;
using Pwiz.Data.MsData.Sources;
using Pwiz.Data.MsData.Spectra;

namespace MARS.Pwiz;

/// <summary>
/// Records in the output what was done to it, by which program and which version.
/// </summary>
/// <remarks>
/// <para>
/// mzML keeps this in three lists: <c>sourceFileList</c> (what it was made from),
/// <c>softwareList</c> (what made it) and <c>dataProcessingList</c> (what was done, in order,
/// each step naming its software). A program that changes the data is expected to add itself to
/// the last two. Until this existed a corrected file could not be told from the original
/// except by its name.
/// </para>
/// <para>
/// The steps the input already recorded are kept, and MARS's is added after them, in a
/// <c>dataProcessing</c> of its own that only the spectrum list points at. The chromatograms
/// are copied unchanged, so they go on pointing at the history they came with.
/// </para>
/// </remarks>
internal static class Provenance
{
    /// <summary>
    /// There is no PSI-MS term for MARS. This one takes the program's name as its value, and is
    /// what the vocabulary offers software that has no term of its own.
    /// </summary>
    private const CVID MarsTerm = CVID.MS_custom_unreleased_software_tool;

    public const string SoftwareName = "MARS";

    public const string ProcessingId = "MARS_mz_calibration";

    /// <summary>
    /// Adds this run of MARS to the document's history and returns the processing the corrected
    /// spectrum list should name.
    /// </summary>
    /// <param name="centroided">Whether MARS asks the vendor to centroid spectra as it reads
    /// them, which is a step of its own.</param>
    public static DataProcessing Record(MSData msd, string inputPath, bool centroided)
    {
        DataProcessing? readBy = msd.Run.SpectrumList?.DataProcessing;
        DataProcessing? original = MergeReaderStep(msd, inputPath, readBy);

        var history = new DataProcessing(Unique(ProcessingId, msd.DataProcessings.Select(dp => dp.Id)));
        foreach (ProcessingMethod step in (original ?? readBy)?.ProcessingMethods ?? new List<ProcessingMethod>())
            Append(history, step, step.Software);

        // Reading an mzML and writing it again is a conversion in its own right, and pwiz does
        // both here. For a vendor file this step is already the first one in the history.
        if (original is not null && readBy is not null && !ReferenceEquals(original, readBy))
        {
            foreach (ProcessingMethod step in readBy.ProcessingMethods) Append(history, step, step.Software);
        }

        if (centroided)
        {
            var picking = new ProcessingMethod();
            picking.Set(CVID.MS_peak_picking);
            picking.UserParams.Add(new UserParam("vendor peak picking of profile spectra"));
            Append(history, picking, readBy?.ProcessingMethods.FirstOrDefault()?.Software);
        }

        var calibration = new ProcessingMethod();
        calibration.Set(CVID.MS_m_z_calibration);
        calibration.UserParams.Add(new UserParam("MARS corrected", "m/z of the MS2 spectra"));
        Append(history, calibration, MarsSoftware(msd));

        msd.DataProcessings.Add(history);
        return history;
    }

    /// <summary>
    /// Describes the file MARS read: its format, how its spectra are named, and its SHA-1.
    /// </summary>
    /// <remarks>
    /// mzML asks for all three on every source file. pwiz fills in what its readers know, which
    /// for an mzML is the name and location only, and leaves the digest to the caller, as it
    /// does for msconvert.
    /// </remarks>
    public static void DescribeSource(MSData msd, string inputPath)
    {
        List<SourceFile> sources = msd.FileDescription.SourceFiles;
        string name = Path.GetFileName(inputPath);

        // The reader appends the file it read, so the last match is this one and not an
        // ancestor that happened to share its name.
        SourceFile? source = sources.LastOrDefault(
            s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (source is null) return;

        // Hashed here rather than through MSDataFile.CalculateSourceFileSha1, which finds the file
        // from its location URI and strips the leading slash an absolute path has off Windows.
        if (File.Exists(inputPath) && !source.HasCVParam(CVID.MS_SHA_1))
        {
            using FileStream stream = File.OpenRead(inputPath);
            source.Set(CVID.MS_SHA_1, Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant());
        }

        if (!SpectrumSources.IsNative(inputPath)) return;

        source.Id = Unique(source.Id, sources.Where(s => !ReferenceEquals(s, source)).Select(s => s.Id));
        if (!source.HasCVParam(CVID.MS_mzML_format)) source.Set(CVID.MS_mzML_format);

        if (!source.HasCVParamChild(CVID.MS_native_spectrum_identifier_format))
        {
            // The ids are carried through untouched, so they are still in the format of
            // whatever first named them.
            CVParam? format = sources
                .Select(s => s.CvParamChild(CVID.MS_native_spectrum_identifier_format))
                .FirstOrDefault(p => p.Cvid != CVID.CVID_Unknown);
            if (format is not null) source.Set(format.Cvid);
        }
    }

    /// <summary>
    /// For an mzML input, finds the processing its spectra were recorded under, and removes the
    /// separate one pwiz added on reading it. Returns null for any other input.
    /// </summary>
    /// <remarks>
    /// pwiz always calls the one it adds <c>pwiz_Reader_conversion</c>, so an mzML that has been
    /// through pwiz before ends up with two of that name - and they are XML ids, which have to
    /// be unique - while its spectra and chromatograms lose the reference to their real history.
    /// The step itself is not lost: <see cref="Record"/> puts it into the history it returns.
    /// </remarks>
    private static DataProcessing? MergeReaderStep(MSData msd, string inputPath, DataProcessing? readBy)
    {
        if (!SpectrumSources.IsNative(inputPath)) return null;

        List<DataProcessing> recorded =
            msd.DataProcessings.Where(dp => !ReferenceEquals(dp, readBy)).ToList();
        if (recorded.Count == 0) return null;

        string? reference = SpectrumProcessingReference(inputPath);
        DataProcessing original = recorded.FirstOrDefault(dp => dp.Id == reference) ?? recorded[0];

        if (readBy is not null) msd.DataProcessings.RemoveAll(dp => ReferenceEquals(dp, readBy));
        if (msd.Run.ChromatogramList is ChromatogramListSimple chromatograms &&
            ReferenceEquals(chromatograms.Dp, readBy))
        {
            // pwiz has overwritten the chromatograms' reference, and the original is past the
            // last spectrum. They share the spectra's history except in a file MARS wrote,
            // where they were given the one it started from.
            chromatograms.Dp = !NamesMars(original)
                ? original
                : recorded.FirstOrDefault(dp => !NamesMars(dp)) ?? original;
        }

        return original;
    }

    /// <summary>
    /// The <c>defaultDataProcessingRef</c> of the input's spectrum list. pwiz replaces it with
    /// its own and does not expose the original. Reads the header only.
    /// </summary>
    private static string? SpectrumProcessingReference(string path)
    {
        try
        {
            using XmlReader reader = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreWhitespace = true,
            });

            return reader.ReadToFollowing("spectrumList")
                ? XmlIdEncoding.Decode(reader.GetAttribute("defaultDataProcessingRef") ?? string.Empty)
                : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool NamesMars(DataProcessing processing) =>
        processing.ProcessingMethods.Any(m => m.Software is not null && IsMars(m.Software));

    private static bool IsMars(Software software) => software.CvParam(MarsTerm).Value == SoftwareName;

    /// <summary>This version of MARS in the software list, added unless it is already there.</summary>
    private static Software MarsSoftware(MSData msd)
    {
        Software? existing = msd.Software.FirstOrDefault(s => s.Version == MarsInfo.Version && IsMars(s));
        if (existing is not null) return existing;

        var software = new Software(
            Unique($"{SoftwareName}_{MarsInfo.Version}", msd.Software.Select(s => s.Id)),
            new CVParam(MarsTerm, SoftwareName),
            MarsInfo.Version);
        msd.Software.Add(software);
        return software;
    }

    /// <summary>Copied, because the order is a property of the step and differs per history.</summary>
    private static void Append(DataProcessing history, ProcessingMethod step, Software? software)
    {
        var copy = new ProcessingMethod { Order = history.ProcessingMethods.Count, Software = software };
        copy.ParamGroups.AddRange(step.ParamGroups);
        copy.CVParams.AddRange(step.CVParams);
        copy.UserParams.AddRange(step.UserParams);
        history.ProcessingMethods.Add(copy);
    }

    private static string Unique(string id, IEnumerable<string> taken)
    {
        var used = new HashSet<string>(taken, StringComparer.Ordinal);
        if (!used.Contains(id)) return id;

        int suffix = 2;
        while (used.Contains($"{id}_{suffix}")) suffix++;
        return $"{id}_{suffix}";
    }
}
