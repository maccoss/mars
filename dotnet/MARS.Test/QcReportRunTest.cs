// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using MARS.Core;
using MARS.Report;
using Xunit;

namespace MARS.Test;

/// <summary>
/// The report figures that look at the input files one at a time: error by file, the
/// instrument temperatures, and cross-validation folds labelled by the file they held out.
/// </summary>
public sealed class QcReportRunTest
{
    private static readonly string[] Runs = { "first_run.mzML", "second_run.mzML" };

    /// <summary>Two runs of 300 rows, the first offset by +0.05 Th and the second by -0.05.</summary>
    private static QcHtmlReport.Data BuildData(
        IReadOnlyList<(string, IReadOnlyList<(int, TemperatureData)>)>? temperatures = null,
        CrossValidationReport? crossValidation = null)
    {
        const int perRun = 300;
        int rows = perRun * Runs.Length;
        var before = new double[rows];
        var after = new double[rows];
        var rt = new double[rows];
        var mz = new double[rows];

        for (int i = 0; i < rows; i++)
        {
            double offset = i < perRun ? 0.05 : -0.05;
            double noise = (((i * 37) % 19) - 9) * 0.002;
            before[i] = offset + noise;
            after[i] = noise;
            rt[i] = (i % perRun) / 10.0;
            mz[i] = 300 + (i % perRun * 3);
        }

        return new QcHtmlReport.Data
        {
            ErrorBefore = before,
            ErrorAfter = after,
            RetentionTime = rt,
            FragmentMz = mz,
            Features = Array.Empty<(string, double[])>(),
            ImportanceNames = Array.Empty<string>(),
            Importance = Array.Empty<double>(),
            CrossValidation = crossValidation,
            RunNames = Runs,
            RowsPerRun = new[] { perRun, perRun },
            Temperatures = temperatures ?? Array.Empty<(string, IReadOnlyList<(int, TemperatureData)>)>(),
        };
    }

    private static string Render(QcHtmlReport.Data data)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".html");
        try
        {
            QcHtmlReport.Write(
                path, data, statistics: null,
                new MatchStatistics { SpectraSeen = 10, FragmentsMatched = data.ErrorBefore.Length },
                Runs, "0.3 Th", "26.1.0");
            return File.ReadAllText(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static TemperatureData Trace(Func<double, double> celsius, string source)
    {
        var time = new double[61];
        var value = new double[61];
        for (int i = 0; i < time.Length; i++)
        {
            time[i] = i * 0.5;
            value[i] = celsius(time[i]);
        }

        return new TemperatureData(time, value, source);
    }

    [Fact]
    public void ShowsTheErrorOfEachFile()
    {
        string html = Render(BuildData());

        Assert.Contains("Error by input file", html, StringComparison.Ordinal);
        Assert.Contains(">first_run<", html, StringComparison.Ordinal);
        Assert.Contains(">second_run<", html, StringComparison.Ordinal);
    }

    [Fact]
    public void OneFileGetsNoPerFileFigure()
    {
        // With one file the figure would repeat the histogram.
        QcHtmlReport.Data two = BuildData();
        var one = new QcHtmlReport.Data
        {
            ErrorBefore = two.ErrorBefore,
            ErrorAfter = two.ErrorAfter,
            RetentionTime = two.RetentionTime,
            FragmentMz = two.FragmentMz,
            Features = two.Features,
            ImportanceNames = two.ImportanceNames,
            Importance = two.Importance,
            RunNames = new[] { "only.mzML" },
            RowsPerRun = new[] { two.ErrorBefore.Length },
        };

        Assert.DoesNotContain("Error by input file", Render(one), StringComparison.Ordinal);
    }

    [Fact]
    public void EachFileBoxSitsAtThatFilesOffset()
    {
        QcHtmlReport.Data data = BuildData();
        Charts.RunBox first = Charts.RunBox.Of(data.ErrorBefore.AsSpan(0, 300));
        Charts.RunBox second = Charts.RunBox.Of(data.ErrorBefore.AsSpan(300, 300));

        Assert.InRange(first.P50, 0.04, 0.06);
        Assert.InRange(second.P50, -0.06, -0.04);
        Assert.True(first.P10 <= first.P25 && first.P25 <= first.P50
                    && first.P50 <= first.P75 && first.P75 <= first.P90);
        Assert.Equal(300, first.Rows);
    }

    [Fact]
    public void RunLabelsDropTheExtensionAndElideTheMiddle()
    {
        Assert.Equal("Ste_2024_0919_run_011", Charts.ShortRunName(System.IO.Path.Combine("data", "Ste_2024_0919_run_011.mzML")));
        Assert.Equal("sample", Charts.ShortRunName("sample.mzML.gz"));

        string longName = Charts.ShortRunName(new string('a', 30) + new string('b', 30) + ".raw", 20);
        Assert.Equal(20, longName.Length);
        Assert.StartsWith("aaaaaaaa...", longName, StringComparison.Ordinal);
        Assert.EndsWith("bbbbbbbbb", longName, StringComparison.Ordinal);
    }

    [Fact]
    public void DrawsEachTemperatureWithHowFarItMoves()
    {
        // The first run warms by 3 degrees over the gradient; the second holds at 52.
        var traces = new List<(int, TemperatureData)>
        {
            (0, Trace(t => 50 + (t / 10.0), "RFA2")),
            (1, Trace(_ => 52, "RFA2")),
        };

        (double within, double across) = QcHtmlReport.TemperatureSpread(traces);
        Assert.InRange(within, 2.8, 3.0);
        Assert.InRange(across, 0.4, 0.6);

        string html = Render(BuildData(new[] { ("rfa2_temp", (IReadOnlyList<(int, TemperatureData)>)traces) }));
        Assert.Contains("Instrument temperatures", html, StringComparison.Ordinal);
        Assert.Contains("<h3>RFA2 temperature</h3>", html, StringComparison.Ordinal);
        Assert.Contains("(2 of 2 files have a log)", html, StringComparison.Ordinal);
        Assert.Contains("polyline", html, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTemperatureDirectoryMeansNoTemperatureSection()
    {
        Assert.DoesNotContain("Instrument temperatures", Render(BuildData()), StringComparison.Ordinal);
    }

    [Fact]
    public void FoldsSplitByFileAreLabelledWithTheFile()
    {
        static FoldMetrics Fold(double mad) => new()
        {
            Rows = 300, Mad = mad, Rms = mad * 2, StdDev = mad * 2, Median = 0, PearsonR = 0.6, MadBefore = 0.05,
        };

        var cv = new CrossValidationReport
        {
            Folds = 2,
            Groups = 2,
            PerFold = new[] { Fold(0.010), Fold(0.012) },
            RunOfFold = new[] { 0, 1 },
            OutOfFold = Fold(0.011),
            InSample = Fold(0.009),
        };

        string html = Render(BuildData(crossValidation: cv));

        Assert.Contains("one per input file", html, StringComparison.Ordinal);
        Assert.Contains("1 &middot; first_run", html, StringComparison.Ordinal);
        Assert.Contains("2 &middot; second_run", html, StringComparison.Ordinal);
        Assert.Contains("on files it had not seen", html, StringComparison.Ordinal);
        Assert.DoesNotContain("folds split by peptide", html, StringComparison.Ordinal);
    }
}
