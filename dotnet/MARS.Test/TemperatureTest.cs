// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MARS.Core;
using MARS.IO;
using Xunit;

namespace MARS.Test;

public sealed class TemperatureTest : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public TemperatureTest() => Directory.CreateDirectory(_directory);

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

    private void WriteTrace(string source, string run, double start, double step)
    {
        using var writer = new StreamWriter(Path.Combine(_directory, $"{source}-{run}.csv"));
        writer.WriteLine("Exported chromatogram");
        writer.WriteLine($"Time(min),{source} Temperature");
        for (int i = 0; i < 10; i++)
        {
            writer.WriteLine(FormattableString.Invariant($"{i * 0.5:F2},{start + (i * step):F2}"));
        }
    }

    [Fact]
    public void FindsEveryRfSensorForARun()
    {
        WriteTrace("RFA1", "run", 49.0, 0.1);
        WriteTrace("RFA2", "run", 54.0, -0.2);
        WriteTrace("RFC1", "run", 37.5, 0.05);
        WriteTrace("RFC2", "run", 44.0, 0.0);
        WriteTrace("RFA1", "other", 10.0, 0.0);

        TemperatureSet set = TemperatureCsvReader.Find(Path.Combine(_directory, "run.mzML"), _directory);

        Assert.Equal(MarsFeatures.TemperatureFeatures.OrderBy(f => f), set.Features.OrderBy(f => f));
        Assert.Equal(49.0, set.At(MarsFeature.Rfa1Temp, 0.0), 6);
        Assert.Equal(53.8, set.At(MarsFeature.Rfa2Temp, 0.5), 6);
        Assert.Equal(37.6, set.At(MarsFeature.Rfc1Temp, 1.0), 6);
    }

    /// <summary>
    /// SpectrumCorrector reads each temperature from a fixed slot in this order rather than
    /// looking it up per peak, so the order is pinned here.
    /// </summary>
    [Fact]
    public void TemperatureSlotOrderIsFixed()
    {
        Assert.Equal(
            new[] { MarsFeature.Rfa2Temp, MarsFeature.Rfc2Temp, MarsFeature.Rfa1Temp, MarsFeature.Rfc1Temp },
            MarsFeatures.TemperatureFeatures);
    }

    [Fact]
    public void ASensorWithoutATraceIsMissingNotZero()
    {
        WriteTrace("RFA1", "run", 49.0, 0.1);

        TemperatureSet set = TemperatureCsvReader.Find(Path.Combine(_directory, "run.mzML"), _directory);

        Assert.Equal(new[] { MarsFeature.Rfa1Temp }, set.Features);
        Assert.True(double.IsNaN(set.At(MarsFeature.Rfc2Temp, 1.0)));
    }

    [Fact]
    public void CollectsOnlyTheSensorsThatHaveTraces()
    {
        MarsFeature[] collected = FragmentMatcher.CollectedFeatures(
            InjectionTimeUse.Varying, new System.Collections.Generic.HashSet<MarsFeature> { MarsFeature.Rfa1Temp, MarsFeature.Rfc2Temp });

        Assert.Contains(MarsFeature.Rfa1Temp, collected);
        Assert.Contains(MarsFeature.Rfc2Temp, collected);
        Assert.DoesNotContain(MarsFeature.Rfa2Temp, collected);
        Assert.DoesNotContain(MarsFeature.Rfc1Temp, collected);
    }

    [Fact]
    public void NewSensorsAreAppendedSoOlderModelsKeepTheirOrder()
    {
        // A model file records its features by name and the enum value is the slot order.
        // Appending keeps every model trained before RFA1/RFC1 existed loadable unchanged.
        Assert.Equal(20, (int)MarsFeature.Rfa2Temp);
        Assert.Equal(21, (int)MarsFeature.Rfc2Temp);
        Assert.Equal("rfa1_temp", MarsFeatures.NameOf(MarsFeature.Rfa1Temp));
        Assert.Equal("rfc1_temp", MarsFeatures.NameOf(MarsFeature.Rfc1Temp));
        Assert.Equal(MarsFeatures.Count, MarsFeatures.Names.Length);
    }
    /// <summary>
    /// A cohort whose mass error follows RFA1 temperature, 0.01 Th per degree around 50 C,
    /// with temperatures between 45 and 55 C.
    /// </summary>
    internal static MatchTable TemperatureDrivenMatches(bool withTemperature, int rows = 6000)
    {
        var collect = new List<MarsFeature>
        {
            MarsFeature.PrecursorMz, MarsFeature.FragmentMz, MarsFeature.LogTic, MarsFeature.LogIntensity,
        };
        if (withTemperature) collect.Add(MarsFeature.Rfa1Temp);

        var table = new MatchTable(collect.ToArray());
        var random = new Random(9);
        for (int i = 0; i < rows; i++)
        {
            double temperature = 45.0 + (10.0 * random.NextDouble());
            table.Set(MarsFeature.PrecursorMz, 500.0);
            table.Set(MarsFeature.FragmentMz, 200.0 + (random.NextDouble() * 1000.0));
            table.Set(MarsFeature.LogTic, 6.0);
            table.Set(MarsFeature.LogIntensity, 4.0);
            if (withTemperature) table.Set(MarsFeature.Rfa1Temp, temperature);
            table.DeltaMz.Add((0.01 * (temperature - 50.0)) + ((random.NextDouble() - 0.5) * 0.004));
            table.ObservedIntensity.Add(1e4);
            table.PeptideGroup.Add(i / 6);
            table.CommitRow();
        }

        return table;
    }

    internal static readonly CalibrationOptions Quick = new() { ImportanceSampleRows = 0, CvFolds = 0 };

    [Fact]
    public void AModelUsingTemperatureCarriesAFallbackWithoutIt()
    {
        MzCalibrator withTemperature = MzCalibrator.Fit(TemperatureDrivenMatches(true), Quick, 0);
        MzCalibrator without = MzCalibrator.Fit(TemperatureDrivenMatches(false), Quick, 0);

        Assert.True(withTemperature.Features.Contains(MarsFeature.Rfa1Temp));
        Assert.NotNull(withTemperature.Fallback);
        Assert.False(withTemperature.Fallback!.Features.Contains(MarsFeature.Rfa1Temp));
        Assert.Null(without.Fallback);
    }

    [Fact]
    public void ARunWithoutItsLogIsCorrectedByTheFallback()
    {
        MzCalibrator calibrator = MzCalibrator.Fit(TemperatureDrivenMatches(true), Quick, 0);

        var withLog = new TemperatureSet { Rfa1 = new TemperatureData(new[] { 0.0 }, new[] { 50.0 }, "RFA1") };
        Assert.Same(calibrator, calibrator.For(withLog));
        Assert.Same(calibrator.Fallback, calibrator.For(new TemperatureSet()));
        Assert.Same(calibrator.Fallback, calibrator.For(null));
    }

    [Fact]
    public void TheFallbackPredictsTheAverageWhereZeroWouldPredictTheColdestRun()
    {
        MzCalibrator calibrator = MzCalibrator.Fit(TemperatureDrivenMatches(true), Quick, 0);

        // Row in model order: precursor, fragment, log TIC, log intensity, then RFA1.
        double missingAsZero = calibrator.PredictDelta(new[] { 500.0, 600.0, 6.0, 4.0, 0.0 });
        double fallback = calibrator.Fallback!.PredictDelta(new[] { 500.0, 600.0, 6.0, 4.0 });

        // 0 C sends the trees down the branch for the coldest spectra, about -0.05 Th. The
        // fallback, knowing nothing about temperature, predicts the cohort's average, about 0.
        Assert.True(missingAsZero < -0.04, $"0.0 substitution predicted {missingAsZero:R}");
        Assert.True(Math.Abs(fallback) < 0.01, $"fallback predicted {fallback:R}");
    }

    [Fact]
    public void TheFallbackSurvivesTheModelFile()
    {
        MzCalibrator original = MzCalibrator.Fit(TemperatureDrivenMatches(true), Quick, 0);
        string path = Path.Combine(_directory, "model.json");
        MarsModelIo.Save(original, path);
        MzCalibrator reloaded = MarsModelIo.Load(path);

        Assert.NotNull(reloaded.Fallback);
        Assert.Equal(original.Fallback!.Features.Names(), reloaded.Fallback!.Features.Names());
        var row = new[] { 500.0, 700.0, 6.0, 4.0 };
        Assert.Equal(original.Fallback.PredictDelta(row), reloaded.Fallback.PredictDelta(row));
    }

    /// <summary>
    /// The labels exactly as a Stellar status log spells them, including RFC1's "Temp" and
    /// the neighbouring readings that must not be mistaken for the four sensors.
    /// </summary>
    [Theory]
    [InlineData("RFA1 Temperature {°C}", MarsFeature.Rfa1Temp)]
    [InlineData("RFA2 Temperature {°C}", MarsFeature.Rfa2Temp)]
    [InlineData("RFC1 Temp {°C}", MarsFeature.Rfc1Temp)]
    [InlineData("RFC2 Temperature {°C}", MarsFeature.Rfc2Temp)]
    [InlineData("RFC2 Temperature (°C):", MarsFeature.Rfc2Temp)]
    public void StatusLogLabelsNameTheirSensor(string label, MarsFeature expected)
    {
        Assert.Equal(expected, StatusLogTemperatures.FeatureOf(label));
    }

    [Theory]
    [InlineData("RFC1 Diode A Temp {°C}")]
    [InlineData("RFC2 Diode B Temperature {°C}")]
    [InlineData("RFA1 Modulation {V}")]
    [InlineData("RFA2 RF Voltage {V}")]
    [InlineData("RD Temperature {°C}")]
    [InlineData("Ion Transfer Tube Temp {°C}")]
    [InlineData("WFG Temperature {°C}")]
    public void OtherStatusLogReadingsAreNotSensors(string label)
    {
        Assert.Null(StatusLogTemperatures.FeatureOf(label));
    }

    [Fact]
    public void AStatusLogBecomesTheRunsTemperatureSet()
    {
        var traces = new (string, IReadOnlyList<double>, IReadOnlyList<string>)[]
        {
            ("RFA1 Temperature {°C}", new[] { 0.0, 0.5, 1.0 }, new[] { "49.2", "49.1", "49.0" }),
            ("RFC1 Diode A Temp {°C}", new[] { 0.0, 0.5 }, new[] { "58.9", "58.9" }),
            ("RFC1 Temp {°C}", new[] { 0.0, 0.5, 1.0 }, new[] { "37.4", "n/a", "37.6" }),
            ("RFC2 Temperature {°C}", new[] { 0.0 }, new[] { "" }),
        };

        TemperatureSet set = StatusLogTemperatures.FromTraces(traces, "run.raw");

        // RFC2 had no readable value, so it is missing rather than a zero-degree trace.
        Assert.Equal(new[] { MarsFeature.Rfa1Temp, MarsFeature.Rfc1Temp }, set.Features.OrderBy(f => f));
        Assert.Equal(49.1, set.At(MarsFeature.Rfa1Temp, 0.5), 6);

        // The diode is a different sensor; the unreadable sample is skipped, not read as 0.
        Assert.Equal(2, set.Get(MarsFeature.Rfc1Temp)!.Count);
        Assert.Equal(37.4, set.At(MarsFeature.Rfc1Temp, 0.2), 6);
        Assert.Equal(37.6, set.At(MarsFeature.Rfc1Temp, 0.9), 6);
    }

    /// <summary>A run that reports a fixed set of status log temperatures, or none.</summary>
    private sealed class LoggedSource : ISpectrumSource
    {
        private readonly Func<TemperatureSet?> _temperatures;

        public LoggedSource(string path, Func<TemperatureSet?> temperatures)
        {
            Path = path;
            _temperatures = temperatures;
        }

        public string Path { get; }

        public long Length => 0;

        public double? AcquisitionStartTime => 0;

        public MassAnalyzerClass Analyzer => MassAnalyzerClass.UnitResolution;

        public IEnumerable<SpectrumRecord> ReadSpectra(int? msLevel = 2) => Array.Empty<SpectrumRecord>();

        public TemperatureSet? ReadTemperatures() => _temperatures();

        public void Dispose()
        {
        }
    }

    [Fact]
    public void ARunsOwnStatusLogWinsOverTheCsvDirectory()
    {
        WriteTrace("RFA1", "run", 10.0, 0.0);
        var logged = new TemperatureSet { Rfa1 = new TemperatureData(new[] { 0.0 }, new[] { 49.0 }, "RFA1") };
        using var source = new LoggedSource(Path.Combine(_directory, "run.raw"), () => logged);

        TemperatureSet? set = MARS.Cli.CalibrateCommand.TemperaturesFor(source, _directory);

        Assert.Same(logged, set);
    }

    [Fact]
    public void AnMzMLTakesItsTemperaturesFromTheCsvDirectory()
    {
        WriteTrace("RFA1", "run", 10.0, 0.0);
        using var source = new LoggedSource(Path.Combine(_directory, "run.mzML"), () => null);

        Assert.Equal(10.0, MARS.Cli.CalibrateCommand.TemperaturesFor(source, _directory)!.At(MarsFeature.Rfa1Temp, 1.0), 6);
        Assert.Null(MARS.Cli.CalibrateCommand.TemperaturesFor(source, null));
    }

    [Fact]
    public void AnUnreadableStatusLogIsMissingNotFatal()
    {
        using var source = new LoggedSource(
            Path.Combine(_directory, "run.raw"), () => throw new InvalidDataException("corrupt"));

        // A set holding no sensors, not null: the run was read, its log just gave nothing.
        Assert.True(MARS.Cli.CalibrateCommand.TemperaturesFor(source, null)!.IsEmpty);
    }

    /// <summary>
    /// --temperature-dir is for mzML only. A .raw whose log holds no sensor, or cannot be read,
    /// must not pick up a CSV that happens to share its name: that would select the full model
    /// on readings that are not the run's own, where the fallback is the right answer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARawNeverFallsBackToTheCsvDirectory(bool unreadable)
    {
        WriteTrace("RFA1", "run", 10.0, 0.0);
        using var source = new LoggedSource(
            Path.Combine(_directory, "run.raw"),
            () => unreadable ? throw new InvalidDataException("corrupt") : new TemperatureSet());

        TemperatureSet? set = MARS.Cli.CalibrateCommand.TemperaturesFor(source, _directory);

        Assert.NotNull(set);
        Assert.True(set!.IsEmpty);
    }

    [Fact]
    public void ATemperatureMissingFromSomeFilesIsNotUsed()
    {
        var found = new Dictionary<MarsFeature, int>
        {
            [MarsFeature.Rfa2Temp] = 6,
            [MarsFeature.Rfa1Temp] = 4,
        };

        HashSet<MarsFeature> usable = MARS.Cli.CalibrateCommand.TemperaturesInEveryFile(found, 6);

        Assert.Equal(new[] { MarsFeature.Rfa2Temp }, usable);
    }
}
