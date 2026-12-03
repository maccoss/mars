// Copyright (c) University of Washington 2026. Licensed under the MIT License.
//
// TestData/stellar-3scans.raw is a three-spectrum Stellar run from ProteoWizard's own Thermo
// reader tests; see TestData/README.md. It is the one place the status log temperatures are
// read from a real file, end to end. Reading a .raw needs pwiz with the vendor licences
// accepted and an x64 process, so outside that every test here returns without checking
// anything - the vendor CI job, on Windows x64, is where they run.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using MARS.Cli;
using MARS.Core;
using MARS.IO;
using MARS.Pwiz;
using Xunit;

namespace MARS.Test;

public sealed class RawTemperatureTest : IDisposable
{
    private static readonly string Raw =
        Path.Combine(TestPaths.SolutionDirectory, "MARS.Test", "TestData", "stellar-3scans.raw");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public RawTemperatureTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Whether this build and process can open a .raw at all.</summary>
    private static bool CanReadRaw =>
        PwizOutput.Available && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    [Fact]
    public void AStellarRawCarriesItsFourRfTemperatures()
    {
        if (!CanReadRaw) return;

        using ISpectrumSource source = SpectrumSources.Open(Raw);
        Assert.Equal(MassAnalyzerClass.UnitResolution, source.Analyzer);

        TemperatureSet? set = source.ReadTemperatures();
        Assert.NotNull(set);
        Assert.Equal(MarsFeatures.TemperatureFeatures.OrderBy(f => f), set!.Features.OrderBy(f => f));

        foreach (MarsFeature feature in MarsFeatures.TemperatureFeatures)
            Assert.Equal(16, set.Get(feature)!.Count);

        // The readings the status log holds at the start of the run, as the vendor SDK
        // reports them.
        Assert.Equal(44.9, set.At(MarsFeature.Rfa1Temp, 0.0), 6);
        Assert.Equal(49.8, set.At(MarsFeature.Rfa2Temp, 0.0), 6);
        Assert.Equal(37.0, set.At(MarsFeature.Rfc1Temp, 0.0), 6);
        Assert.Equal(31.5, set.At(MarsFeature.Rfc2Temp, 0.0), 6);
    }

    [Fact]
    public void TheStatusLogWinsOverACsvForTheSameRun()
    {
        if (!CanReadRaw) return;

        // A CSV beside the run claiming a very different RFA1. The run's own log must win.
        using (var writer = new StreamWriter(Path.Combine(_directory, "RFA1-stellar-3scans.csv")))
        {
            writer.WriteLine("Time(min),RFA1 Temperature");
            writer.WriteLine("0.00,10.0");
            writer.WriteLine("1.00,10.0");
        }

        using ISpectrumSource source = SpectrumSources.Open(Raw);
        TemperatureSet? set = CalibrateCommand.TemperaturesFor(source, _directory);

        Assert.Equal(44.9, set!.At(MarsFeature.Rfa1Temp, 0.26), 6);
    }

    /// <summary>
    /// mars apply on the .raw, with a model whose correction follows RFA1 - 0.01 Th per degree
    /// around 50 C, fitted between 45 and 55 C. The run's own status log says 44.9 C, so the
    /// full model shifts every peak up by about 0.05 Th. Had the temperatures not reached it,
    /// the fallback would have been used and moved them by about nothing, which is what
    /// distinguishes the two.
    /// </summary>
    [Fact]
    public void ApplyCorrectsARawRunWithItsOwnTemperatures()
    {
        if (!CanReadRaw) return;

        MzCalibrator model = MzCalibrator.Fit(
            TemperatureTest.TemperatureDrivenMatches(true), TemperatureTest.Quick, 0);
        Assert.NotNull(model.Fallback);
        string modelPath = Path.Combine(_directory, "model.json");
        MarsModelIo.Save(model, modelPath);

        int exit = Program.Main(new[] { "apply", "--model", modelPath, "--output-dir", _directory, Raw });
        Assert.Equal(Program.ExitSuccess, exit);

        List<double[]> before = Ms2Peaks(SpectrumSources.Open(Raw));
        List<double[]> after = Ms2Peaks(
            new MzMLSpectrumSource(CorrectedFileWriter.OutputPathFor(Raw, _directory, MarsOutputFormat.MzML)));

        Assert.Equal(3, before.Count);
        Assert.Equal(before.Count, after.Count);

        var shifts = new List<double>();
        for (int s = 0; s < before.Count; s++)
        {
            Assert.Equal(before[s].Length, after[s].Length);
            for (int i = 0; i < before[s].Length; i++) shifts.Add(after[s][i] - before[s][i]);
        }

        shifts.Sort();
        double median = shifts[shifts.Count / 2];
        Assert.InRange(median, 0.03, 0.07);
    }

    private static List<double[]> Ms2Peaks(ISpectrumSource source)
    {
        using (source)
        {
            // The record is reused between spectra, so each m/z array is copied.
            return source.ReadSpectra(2).Select(r => r.Mz.ToArray()).ToList();
        }
    }
}
