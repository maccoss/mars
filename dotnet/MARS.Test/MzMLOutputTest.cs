// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// What a corrected file has to be: an mzML whose index, checksum and history are right, with
// nothing changed but the MS2 m/z values.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MARS.Cli;
using MARS.Core;
using MARS.IO;
using MARS.Pwiz;
using Xunit;

namespace MARS.Test;

/// <remarks>
/// Writing needs pwiz, so each of these returns at once in a build without it. The vendor job
/// in CI is the one that runs them.
/// </remarks>
public sealed class MzMLOutputTest : IDisposable
{
    private static readonly XNamespace Mz = "http://psi.hupo.org/ms/mzml";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "mars-output-" + Guid.NewGuid().ToString("N")[..12]);

    public MzMLOutputTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A locked temp file must not fail the suite.
        }
    }

    private static string Raw => Path.Combine(
        TestPaths.SolutionDirectory, "MARS.Test", "TestData", "stellar-3scans.raw");

    private static bool CanReadRaw =>
        PwizOutput.Available && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    /// <summary>64-bit zlib m/z beside 32-bit plain intensity catches a writer that reads the
    /// encoding once per spectrum instead of once per array.</summary>
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    public void WrittenBackUncorrectedEveryValueSurvives(bool mz64, bool mzZlib, bool int64, bool intZlib)
    {
        if (!PwizOutput.Available) return;

        string input = Path.Combine(_directory, "input.mzML");
        SyntheticMzML.Write(input, spectrumCount: 30, chromatogramCount: 2,
            mzEncoding: new BinaryArrayEncoding(mz64, mzZlib),
            intensityEncoding: new BinaryArrayEncoding(int64, intZlib));

        string output = Write(input, "output.mzML", model: null);

        MzMLComparison comparison = MzMLComparer.Compare(input, output);
        Assert.Equal(30, comparison.SpectraCompared);
        Assert.Equal(0, comparison.SpectraOnlyInA + comparison.SpectraOnlyInB);
        Assert.True(comparison.MzBitIdentical, string.Join("; ", comparison.Problems));
        Assert.True(comparison.IntensityBitIdentical);

        SpectrumEncoding encoding = MzMLEncoding.Sniff(output);
        Assert.Equal(new[] { mz64, mzZlib, int64, intZlib },
            new[] { encoding.Mz.Bits64, encoding.Mz.Zlib, encoding.Intensity.Bits64, encoding.Intensity.Zlib });
        AssertSound(output, spectra: 30, chromatograms: 2);
    }

    /// <summary>
    /// Correcting changes the length of every array, so every offset in the input's index is
    /// wrong for the output. The output has to carry an index of itself.
    /// </summary>
    [Fact]
    public void ACorrectedFileIsIndexedAsItNowIs()
    {
        if (!PwizOutput.Available) return;

        string input = Path.Combine(_directory, "input.mzML");
        SyntheticMzML.Write(input, spectrumCount: 60, chromatogramCount: 2, peaksPerSpectrum: 200);
        string output = Write(input, "output.mzML", Model);

        AssertSound(output, spectra: 60, chromatograms: 2);
        long[] before = Offsets(input), after = Offsets(output);
        Assert.Equal(before.Length, after.Length);
        Assert.NotEqual(before, after);

        MzMLComparison comparison = MzMLComparer.Compare(input, output);
        Assert.False(comparison.MzBitIdentical);
        Assert.True(comparison.IntensityBitIdentical);
    }

    /// <summary>
    /// MARS writes values that get reprocessed and compared, so the same input must give the
    /// same bytes at any thread count.
    /// </summary>
    [Fact]
    public void OutputIsDeterministicAcrossThreadCounts()
    {
        if (!PwizOutput.Available) return;

        string input = Path.Combine(_directory, "input.mzML");
        SyntheticMzML.Write(input, spectrumCount: 150, chromatogramCount: 1);

        byte[] one = File.ReadAllBytes(Write(input, "one.mzML", Model, threads: 1));
        byte[] many = File.ReadAllBytes(Write(input, "many.mzML", Model, threads: 16));
        Assert.Equal(one, many);
    }

    /// <summary>An mzML with no index is read whole and comes out with one.</summary>
    [Fact]
    public void AnUnindexedInputGainsAnIndex()
    {
        if (!PwizOutput.Available) return;

        string indexed = Path.Combine(_directory, "indexed.mzML");
        SyntheticMzML.Write(indexed, spectrumCount: 12, chromatogramCount: 1);
        string text = File.ReadAllText(indexed);
        int from = text.IndexOf("<mzML", StringComparison.Ordinal);
        int to = text.IndexOf("</mzML>", StringComparison.Ordinal) + "</mzML>".Length;
        string plain = Path.Combine(_directory, "plain.mzML");
        File.WriteAllText(plain, text[from..to], new UTF8Encoding(false));

        AssertSound(Write(plain, "output.mzML", Model), spectra: 12, chromatograms: 1);
    }

    /// <summary>
    /// The convention this exists for: a program that changes the data names itself, its version
    /// and what it did.
    /// </summary>
    [Fact]
    public void ACorrectedRawNamesMarsItsVersionAndWhatItDid()
    {
        if (!CanReadRaw) return;

        string output = Write(Raw, "from-raw.mzML", Model);
        XElement mzml = Load(output);

        XElement software = Assert.Single(SoftwareNamedMars(mzml));
        Assert.Equal(MarsInfo.Version, (string?)software.Attribute("version"));

        XElement[] steps = SpectrumHistory(mzml);
        Assert.Equal(new[] { "MS:1000544", "MS:1001485" }, steps.Select(Accession));
        Assert.Equal((string?)software.Attribute("id"), (string?)steps[^1].Attribute("softwareRef"));

        // Every step but MARS's own belongs to someone else.
        Assert.NotEqual((string?)software.Attribute("id"), (string?)steps[0].Attribute("softwareRef"));

        // The chromatograms were not corrected and must not claim to have been.
        Assert.DoesNotContain("MS:1001485", History(mzml, "chromatogramList").Select(Accession));

        XElement source = Assert.Single(mzml.Descendants(Mz + "sourceFile"));
        Assert.Equal(Sha1(Raw), Value(source, "MS:1000569"));

        AssertSound(output, spectra: 3, chromatograms: 1);
    }

    /// <summary>
    /// A file that has been through pwiz before already holds a step of the name pwiz uses, and
    /// ids must be unique. Three passes is where a clash shows, and each must add to the history
    /// rather than replace it.
    /// </summary>
    [Fact]
    public void EachPassAddsToTheHistoryItWasGiven()
    {
        if (!CanReadRaw) return;

        string first = Write(Raw, "first.mzML", Model);
        string second = Write(first, "second.mzML", Model);
        string third = Write(second, "third.mzML", Model);

        XElement mzml = Load(third);
        Assert.Equal(
            new[] { "MS:1000544", "MS:1001485", "MS:1000544", "MS:1001485", "MS:1000544", "MS:1001485" },
            SpectrumHistory(mzml).Select(Accession));

        // One version of MARS did all three, so it is listed once.
        Assert.Single(SoftwareNamedMars(mzml));
        Assert.DoesNotContain("MS:1001485", History(mzml, "chromatogramList").Select(Accession));

        // What it was made from, oldest first, each described the way mzML asks.
        XElement[] sources = mzml.Descendants(Mz + "sourceFile").ToArray();
        Assert.Equal(new[] { "stellar-3scans.raw", "first.mzML", "second.mzML" },
            sources.Select(s => (string?)s.Attribute("name")));
        Assert.All(sources, s => Assert.NotNull(Value(s, "MS:1000768")));
        Assert.Equal(new[] { Sha1(Raw), Sha1(first), Sha1(second) }, sources.Select(s => Value(s, "MS:1000569")));
        Assert.All(sources.Skip(1), s => Assert.NotNull(Value(s, "MS:1000584")));

        AssertSound(third, spectra: 3, chromatograms: 1);
    }

    /// <summary>Writing a file back uncorrected must not claim a calibration.</summary>
    [Fact]
    public void AnUncorrectedCopyDoesNotClaimACalibration()
    {
        if (!CanReadRaw) return;

        XElement mzml = Load(Write(Raw, "copy.mzML", model: null));
        Assert.Empty(SoftwareNamedMars(mzml));
        Assert.DoesNotContain("MS:1001485", mzml.Descendants(Mz + "processingMethod").Select(Accession));
    }

    /// <summary>mzXML keeps a processing history too.</summary>
    [Fact]
    public void AnMzXmlNamesMarsAndItsVersion()
    {
        if (!CanReadRaw) return;

        string path = Write(Raw, "from-raw.mzXML", Model, format: MarsOutputFormat.MzXml);
        XElement root = XDocument.Load(path).Root!;
        XElement software = Assert.Single(
            root.Descendants().Where(e => e.Name.LocalName == "software"),
            e => ((string?)e.Attribute("name"))?.Contains("MARS", StringComparison.Ordinal) == true ||
                 ((string?)e.Attribute("version")) == MarsInfo.Version);
        Assert.Equal(MarsInfo.Version, (string?)software.Attribute("version"));
    }

    /// <summary>
    /// Base peak, lowest and highest m/z restate values from the array that was corrected, so
    /// leaving them as they were has the spectrum contradict itself.
    /// </summary>
    [Fact]
    public void TheMzTermsFollowTheCorrection()
    {
        if (!CanReadRaw) return;

        string copy = Write(Raw, "copy.mzML", model: null);
        string output = Write(Raw, "corrected.mzML", Model);
        XElement[] before = Load(copy).Descendants(Mz + "spectrum").ToArray();
        XElement[] after = Load(output).Descendants(Mz + "spectrum").ToArray();
        double[][] oldMz = Arrays(copy), newMz = Arrays(output);

        for (int s = 0; s < after.Length; s++)
        {
            Assert.Equal(newMz[s][0], Number(after[s], "MS:1000528"), 9);
            Assert.Equal(newMz[s][^1], Number(after[s], "MS:1000527"), 9);

            int peak = Array.FindIndex(oldMz[s], v => Math.Abs(v - Number(before[s], "MS:1000504")) < 1e-9);
            Assert.True(peak >= 0);
            Assert.Equal(newMz[s][peak], Number(after[s], "MS:1000504"), 9);
            Assert.NotEqual(Number(before[s], "MS:1000504"), Number(after[s], "MS:1000504"));
        }
    }

    /// <summary>The whole command, as a user runs it.</summary>
    [Fact]
    public void ApplyAndVerifyBothProduceASoundFile()
    {
        if (!PwizOutput.Available) return;

        string input = Path.Combine(_directory, "run.mzML");
        SyntheticMzML.Write(input, spectrumCount: 40, chromatogramCount: 1);
        string model = Path.Combine(_directory, "model.json");
        MarsModelIo.Save(Model, model);

        Assert.Equal(Program.ExitSuccess, Program.Main(new[]
            { "apply", input, "--model", model, "--output-dir", _directory, "--validate" }));
        AssertSound(Path.Combine(_directory, "run-mars.mzML"), spectra: 40, chromatograms: 1);

        Assert.Equal(Program.ExitSuccess, Program.Main(new[] { "verify", input }));
        Assert.Equal(Program.ExitSuccess,
            Program.Main(new[] { "verify", Path.Combine(_directory, "run-mars.mzML") }));
    }

    /// <summary>
    /// pwiz reads an indexed mzML through its index and names each spectrum by it, so an offset
    /// that lands on the next spectrum would put that spectrum's peaks under this one's id. Such
    /// an input is refused before anything is written.
    /// </summary>
    [Fact]
    public void AnInputWhoseIndexPointsAtTheWrongSpectrumIsRefused()
    {
        if (!PwizOutput.Available) return;

        string good = Path.Combine(_directory, "good.mzML");
        SyntheticMzML.Write(good, spectrumCount: 20, chromatogramCount: 1);
        string text = File.ReadAllText(good);
        MatchCollection offsets = Regex.Matches(text, "<offset idRef=\"[^\"]*\">(\\d+)</offset>");
        Group fifth = offsets[5].Groups[1], sixth = offsets[6].Groups[1];
        Assert.Equal(fifth.Length, sixth.Length);
        string bad = Path.Combine(_directory, "bad.mzML");
        File.WriteAllText(bad, text[..fifth.Index] + sixth.Value + text[(fifth.Index + fifth.Length)..], new UTF8Encoding(false));

        PwizOutput.RequireUsableIndex(good);
        var error = Assert.Throws<InvalidDataException>(() => PwizOutput.RequireUsableIndex(bad));
        Assert.Contains("1 of 21 entries", error.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => Write(bad, "output.mzML", Model));
        Assert.False(File.Exists(Path.Combine(_directory, "output.mzML")));
    }

    /// <summary>
    /// MARS 26.7.0 wrote every mzML it made from a vendor file with indexListOffset a few bytes
    /// before the index, and every other offset right. pwiz finds the index regardless and reads
    /// the spectra correctly, so such a file is reported as invalid but still taken as input.
    /// </summary>
    [Fact]
    public void AnEarlyIndexListOffsetAloneIsNotRefused()
    {
        if (!PwizOutput.Available) return;

        string good = Path.Combine(_directory, "good.mzML");
        SyntheticMzML.Write(good, spectrumCount: 20, chromatogramCount: 1);
        string text = File.ReadAllText(good);
        Match offset = Regex.Match(text, "<indexListOffset>(\\d+)</indexListOffset>");
        Group digits = offset.Groups[1];
        string early = (long.Parse(digits.Value, CultureInfo.InvariantCulture) - 2).ToString(CultureInfo.InvariantCulture);
        Assert.Equal(digits.Length, early.Length);
        string input = Path.Combine(_directory, "early.mzML");
        File.WriteAllText(input, text[..digits.Index] + early + text[(digits.Index + digits.Length)..], new UTF8Encoding(false));

        IndexValidationResult index = MzMLValidator.Validate(input);
        Assert.Single(index.BadOffsets);
        Assert.Empty(index.BadEntryOffsets);

        PwizOutput.RequireUsableIndex(input);
        string output = Write(input, "output.mzML", Model);
        AssertSound(output, spectra: 20, chromatograms: 1);
        Assert.True(MzMLComparer.Compare(input, output).IntensityBitIdentical);
    }

    /// <summary>
    /// Training reads an mzML with MARS's parser, which takes the selected ion when there is no
    /// isolation window. Correction reads it through pwiz and has to arrive at the same
    /// precursor m/z, or the model is scored on a value it never saw.
    /// </summary>
    [Fact]
    public void ASelectedIonStandsInForAMissingIsolationWindow()
    {
        if (!PwizOutput.Available) return;

        string indexed = Path.Combine(_directory, "indexed.mzML");
        SyntheticMzML.Write(indexed, spectrumCount: 40, chromatogramCount: 1, peaksPerSpectrum: 100);
        string text = File.ReadAllText(indexed);
        text = text[text.IndexOf("<mzML", StringComparison.Ordinal)..(text.IndexOf("</mzML>", StringComparison.Ordinal) + "</mzML>".Length)];

        var window = new Regex("<isolationWindow>.*?name=\"isolation window target m/z\" value=\"([^\"]+)\".*?</isolationWindow>", RegexOptions.Singleline);
        string selected = window.Replace(text, m =>
            "<selectedIonList count=\"1\"><selectedIon><cvParam cvRef=\"MS\" accession=\"MS:1000744\" " +
            "name=\"selected ion m/z\" value=\"" + m.Groups[1].Value + "\" unitCvRef=\"MS\" " +
            "unitAccession=\"MS:1000040\" unitName=\"m/z\"/></selectedIon></selectedIonList>");
        string neither = window.Replace(text, string.Empty);
        Assert.NotEqual(text, selected);

        string Input(string name, string content)
        {
            string path = Path.Combine(_directory, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        string fromWindow = Write(Input("window.mzML", text), "window-out.mzML", PrecursorModel);
        string fromSelected = Write(Input("selected.mzML", selected), "selected-out.mzML", PrecursorModel);
        string fromNeither = Write(Input("neither.mzML", neither), "neither-out.mzML", PrecursorModel);

        MzMLComparison same = MzMLComparer.Compare(fromWindow, fromSelected);
        Assert.Equal(40, same.SpectraCompared);
        Assert.True(same.MzBitIdentical, string.Join("; ", same.Problems));

        // Without either, the model sees no precursor at all: proof that it is used.
        Assert.False(MzMLComparer.Compare(fromWindow, fromNeither).MzBitIdentical);
    }

    /// <summary>A model whose correction depends on the precursor m/z.</summary>
    private static readonly MzCalibrator PrecursorModel = FitPrecursorModel();

    private static MzCalibrator FitPrecursorModel()
    {
        var table = new MatchTable(new[] { MarsFeature.PrecursorMz, MarsFeature.FragmentMz });
        var random = new Random(5);
        for (var i = 0; i < 600; i++)
        {
            double precursorMz = 400 + (random.NextDouble() * 20);
            double fragmentMz = 200 + (random.NextDouble() * 1200);
            table.Set(MarsFeature.PrecursorMz, precursorMz);
            table.Set(MarsFeature.FragmentMz, fragmentMz);
            table.DeltaMz.Add((precursorMz - 400) * 0.01);
            table.ObservedIntensity.Add(1000);
            table.PeptideGroup.Add(i / 8);
            table.CommitRow();
        }

        return MzCalibrator.Fit(table, new CalibrationOptions { CvFolds = 0 }, absoluteTimeOffset: 0);
    }

    private static readonly MzCalibrator Model = FitModel();

    private static MzCalibrator FitModel()
    {
        var table = new MatchTable(new[] { MarsFeature.FragmentMz, MarsFeature.LogIntensity });
        var random = new Random(3);
        for (var i = 0; i < 400; i++)
        {
            double fragmentMz = 200 + (random.NextDouble() * 1200);
            double intensity = 500 + (random.NextDouble() * 100000);
            table.Set(MarsFeature.FragmentMz, fragmentMz);
            table.Set(MarsFeature.LogIntensity, Math.Log10(intensity));
            table.DeltaMz.Add(0.01 + (fragmentMz * 1e-5));
            table.ObservedIntensity.Add(intensity);
            table.PeptideGroup.Add(i / 8);
            table.CommitRow();
        }

        return MzCalibrator.Fit(table, new CalibrationOptions { CvFolds = 0 }, absoluteTimeOffset: 0);
    }

    private string Write(
        string input, string name, MzCalibrator? model, int threads = 4,
        MarsOutputFormat format = MarsOutputFormat.MzML)
    {
        string output = Path.Combine(_directory, name);
        PwizOutput.Write(new PwizWriteRequest
        {
            InputPath = input,
            OutputPath = output,
            Format = format,
            Calibrator = model,
            Encoding = SpectrumSources.IsNative(input) ? MzMLEncoding.Sniff(input) : SpectrumEncoding.Default,
            Threads = threads,
        });
        return output;
    }

    /// <summary>Index, checksum, and an mzML whose ids are unique and whose references resolve.</summary>
    private static void AssertSound(string path, int spectra, int chromatograms)
    {
        IndexValidationResult index = MzMLValidator.Validate(path);
        Assert.True(index.IsIndexed);
        Assert.Empty(index.BadOffsets);
        Assert.Equal(spectra, index.SpectrumOffsets);
        Assert.Equal(chromatograms, index.ChromatogramOffsets);
        Assert.True(index.ChecksumPresent);
        Assert.True(index.ChecksumValid, $"recorded {index.RecordedChecksum}, computed {index.ComputedChecksum}");

        XElement mzml = Load(path);
        foreach (string list in new[] { "cvList", "sourceFileList", "softwareList", "instrumentConfigurationList",
                     "dataProcessingList", "spectrumList", "chromatogramList" })
        {
            foreach (XElement element in mzml.Descendants(Mz + list))
                Assert.Equal(element.Elements().Count(), (int)element.Attribute("count")!);
        }

        string[] ids = mzml.Descendants()
            .Where(e => e.Name.LocalName is "sourceFile" or "software" or "dataProcessing"
                or "instrumentConfiguration" or "referenceableParamGroup")
            .Select(e => (string)e.Attribute("id")!).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());

        foreach (XAttribute reference in mzml.Descendants().Attributes()
                     .Where(a => a.Name.LocalName is "softwareRef" or "dataProcessingRef" or "defaultDataProcessingRef"))
        {
            Assert.Contains(reference.Value, ids);
        }
    }

    private static XElement Load(string path) => XDocument.Load(path).Descendants(Mz + "mzML").Single();

    private static IEnumerable<XElement> SoftwareNamedMars(XElement mzml) =>
        mzml.Descendants(Mz + "software").Where(s => s.Elements().Any(p => (string?)p.Attribute("value") == "MARS"));

    private static XElement[] SpectrumHistory(XElement mzml) => History(mzml, "spectrumList");

    private static XElement[] History(XElement mzml, string list)
    {
        var id = (string?)mzml.Descendants(Mz + list).Single().Attribute("defaultDataProcessingRef");
        XElement[] steps = mzml.Descendants(Mz + "dataProcessing")
            .Single(d => (string?)d.Attribute("id") == id).Elements(Mz + "processingMethod").ToArray();
        Assert.Equal(Enumerable.Range(0, steps.Length), steps.Select(s => (int)s.Attribute("order")!));
        return steps;
    }

    private static string Accession(XElement step) =>
        (string)step.Elements(Mz + "cvParam").First().Attribute("accession")!;

    private static string? Value(XElement element, string accession) =>
        (string?)element.Elements(Mz + "cvParam")
            .SingleOrDefault(p => (string?)p.Attribute("accession") == accession)?.Attribute("value");

    private static double Number(XElement element, string accession) =>
        double.Parse(Value(element, accession)!, CultureInfo.InvariantCulture);

    private static double[][] Arrays(string path) =>
        MzMLFile.ReadSpectra(MzMLFile.Inspect(path), msLevel: null).Select(s => s.Mz.ToArray()).ToArray();

    private static long[] Offsets(string path) =>
        XDocument.Load(path).Descendants(Mz + "offset").Select(o => (long)o).ToArray();

    private static string Sha1(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
    }
}
