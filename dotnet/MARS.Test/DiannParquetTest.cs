// Copyright (c) University of Washington 2026. Licensed under the MIT License.
//
// No DIA-NN output is available in this repository, so the reader is exercised against
// parquet files written by the test. That covers the column handling, the RT-window join
// and the error paths; it does NOT prove agreement with a real DIA-NN release, which is
// still outstanding.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MARS.Core;
using MARS.IO;
using Parquet;
using Parquet.Data;
using Parquet.Schema;
using Xunit;

namespace MARS.Test;

public sealed class DiannParquetTest : IDisposable
{
    private readonly string _directory;

    public DiannParquetTest()
    {
        _directory = Path.Combine(Path.GetTempPath(), "mars-diann-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_directory);
    }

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

    [Fact]
    public void ReadsLibraryAndJoinsRtWindows()
    {
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 3, fragmentsPerPrecursor: 4);
        WriteReport(reportPath, new[]
        {
            ("PEPTIDEA2", "run_01", 10.0, 10.5),
            ("PEPTIDEB2", "run_01", 20.0, 20.5),
            ("PEPTIDEC2", "other_run", 30.0, 30.5),
        });

        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" });

        // The first two precursors are identified in run_01 and take its window. The third is
        // only in another run: kept, it would have no window and be tried against every
        // spectrum, so it is dropped.
        Assert.Equal(2, library.EntryCount);
        Assert.Equal(8, library.FragmentCount);

        Assert.Equal(10.0, library.RtStart[0]);
        Assert.Equal(10.5, library.RtEnd[0]);
        Assert.Equal(20.0, library.RtStart[1]);
        Assert.Equal(20.5, library.RtEnd[1]);

        Assert.Equal(4, library.FragmentStart[1] - library.FragmentStart[0]);
        Assert.All(library.FragmentMz, mz => Assert.True(mz > 0));
    }

    [Fact]
    public void DropsDecoys()
    {
        // DIA-NN writes the decoys it searched with into the library it generates. Their
        // fragments are not in the sample, so anything they match is noise - and a decoy
        // that slipped through without an RT window would be matched everywhere.
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 3, fragmentsPerPrecursor: 4, decoys: new[] { false, true, false });
        WriteReport(
            reportPath,
            new[]
            {
                ("PEPTIDEA2", "run_01", 10.0, 10.5),
                ("PEPTIDEB2", "run_01", 20.0, 20.5),
                ("PEPTIDEC2", "run_01", 30.0, 30.5),
            },
            decoys: new[] { false, false, false });

        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" });

        Assert.Equal(2, library.EntryCount);
        Assert.Equal(10.0, library.RtStart[0]);
        Assert.Equal(30.0, library.RtStart[1]);
    }

    [Theory]
    [InlineData("decoy", "int")]
    [InlineData("is_decoy", "int")]
    [InlineData("IsDecoy", "bool")]
    [InlineData("Decoy", "bool")]
    [InlineData("Decoy", "sbyte")]
    [InlineData("Decoy", "ushort")]
    [InlineData("Decoy", "uint")]
    [InlineData("Decoy", "ulong")]
    public void FindsTheDecoyColumnHoweverItIsSpelled(string column, string type)
    {
        // DIA-NN writes "Decoy" as 0 or 1, but a library that went through another tool on the
        // way can arrive spelled or typed differently - including any integer width, signed
        // or not. Its decoys must still be dropped - and here there is no report window to
        // fall back on, so the column is the only signal.
        string libraryPath = Path.Combine(_directory, "lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(
            libraryPath, precursors: 3, fragmentsPerPrecursor: 2, decoys: new[] { true, false, true },
            decoyColumn: column, decoyType: type);
        WriteReport(reportPath, new[] { ("PEPTIDEB2", "other_run", 10.0, 10.5) });

        var log = new List<string>();
        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" }, log.Add);

        Assert.Equal(1, library.EntryCount);
        Assert.Contains(log, line => line.Contains("2 decoy precursors dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void KeepsEveryEntryWhenNoLibraryIdIsInTheReport()
    {
        // A report that does identify precursors in these runs, but none of them by an ID the
        // library carries - a report from a different search, say. Dropping every entry the
        // report does not identify would leave an empty library; every entry stays instead,
        // unwindowed, and the log says the two files do not match.
        string libraryPath = Path.Combine(_directory, "lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 2, fragmentsPerPrecursor: 2);
        WriteReport(reportPath, new[] { ("OTHERPEPTIDE2", "run_01", 10.0, 10.5) });

        var log = new List<string>();
        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" }, log.Add);

        Assert.Equal(2, library.EntryCount);
        Assert.True(double.IsNaN(library.RtStart[0]));
        Assert.Contains(log, line => line.Contains("same DIA-NN search", StringComparison.Ordinal));
    }

    [Fact]
    public void WarnsWhenDecoysCannotBeToldApart()
    {
        // No decoy column and no window from the report: nothing says which entries are
        // decoys, so the reader must say so rather than match them quietly.
        string libraryPath = Path.Combine(_directory, "lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 2, fragmentsPerPrecursor: 2);
        WriteReport(reportPath, new[] { ("PEPTIDEA2", "other_run", 10.0, 10.5) });

        var log = new List<string>();
        DiannParquetLibraryReader.Load(libraryPath, reportPath, new[] { "run_01.mzML" }, log.Add);

        Assert.Contains(log, line => line.Contains("no decoy column", StringComparison.Ordinal) &&
                                     line.Contains("WARNING", StringComparison.Ordinal));
    }

    [Fact]
    public void ADecoyRowInTheReportGivesNoWindow()
    {
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 2, fragmentsPerPrecursor: 2);
        WriteReport(
            reportPath,
            new[]
            {
                ("PEPTIDEA2", "run_01", 10.0, 10.5),
                ("PEPTIDEB2", "run_01", 20.0, 20.5),
            },
            decoys: new[] { false, true });

        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" });

        Assert.Equal(1, library.EntryCount);
        Assert.Equal(10.0, library.RtStart[0]);
    }

    [Fact]
    public void KeepsEveryEntryWhenTheReportIdentifiesNothingInTheseRuns()
    {
        // A report for other runs gives no windows at all. Dropping every entry would leave
        // nothing to match, so they all stay, unwindowed, as they always have.
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 2, fragmentsPerPrecursor: 2);
        WriteReport(reportPath, new[] { ("PEPTIDEA2", "other_run", 10.0, 10.5) });

        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML" });

        Assert.Equal(2, library.EntryCount);
        Assert.True(double.IsNaN(library.RtStart[0]));
        Assert.True(double.IsNaN(library.RtStart[1]));
    }

    [Fact]
    public void WindowsWidenAcrossRuns()
    {
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        string reportPath = Path.Combine(_directory, "report.parquet");

        WriteLibrary(libraryPath, precursors: 1, fragmentsPerPrecursor: 2);
        WriteReport(reportPath, new[]
        {
            ("PEPTIDEA2", "run_01", 10.0, 10.5),
            ("PEPTIDEA2", "run_02", 9.0, 11.5),
        });

        SpectralLibrary library = DiannParquetLibraryReader.Load(
            libraryPath, reportPath, new[] { "run_01.mzML", "run_02.mzML" });

        // A spectrum from either run has to fall inside the window, so it covers both.
        Assert.Equal(9.0, library.RtStart[0]);
        Assert.Equal(11.5, library.RtEnd[0]);
    }

    [Fact]
    public void AReportHandedInAsALibraryIsNamed()
    {
        string reportPath = Path.Combine(_directory, "report.parquet");
        WriteReport(reportPath, new[] { ("PEPTIDEA2", "run_01", 10.0, 10.5) });

        InvalidDataException error = Assert.Throws<InvalidDataException>(
            () => DiannParquetLibraryReader.Load(reportPath, reportPath, Array.Empty<string>()));

        // Passing report.parquet where report-lib.parquet belongs is the usual mistake, so
        // the message has to say so rather than list missing column names.
        Assert.Contains("report-lib.parquet", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingReportIsExplained()
    {
        string libraryPath = Path.Combine(_directory, "report-lib.parquet");
        WriteLibrary(libraryPath, precursors: 1, fragmentsPerPrecursor: 1);

        FileNotFoundException error = Assert.Throws<FileNotFoundException>(
            () => DiannParquetLibraryReader.Load(libraryPath, null, Array.Empty<string>()));

        Assert.Contains("--diann-report", error.Message, StringComparison.Ordinal);
    }

    private static void WriteLibrary(
        string path, int precursors, int fragmentsPerPrecursor, bool[]? decoys = null,
        string decoyColumn = DiannParquetLibraryReader.DecoyColumn, string decoyType = "int")
    {
        var decoy = new List<int>();
        var precursorId = new List<string>();
        var modifiedSequence = new List<string>();
        var precursorCharge = new List<int>();
        var precursorMz = new List<double>();
        var productMz = new List<double>();
        var relativeIntensity = new List<float>();   // DIA-NN writes this as float
        var fragmentType = new List<string>();
        var fragmentCharge = new List<int>();
        var seriesNumber = new List<int>();

        for (var p = 0; p < precursors; p++)
        {
            string id = "PEPTIDE" + (char)('A' + p) + "2";
            for (var f = 0; f < fragmentsPerPrecursor; f++)
            {
                precursorId.Add(id);
                modifiedSequence.Add("PEPTIDE" + (char)('A' + p));
                precursorCharge.Add(2);
                precursorMz.Add(500.0 + p);
                productMz.Add(300.0 + (p * 10) + f);
                relativeIntensity.Add(1.0f - (f * 0.1f));
                fragmentType.Add(f % 2 == 0 ? "y" : "b");
                fragmentCharge.Add(1);
                seriesNumber.Add(f + 3);
                decoy.Add(decoys is not null && decoys[p] ? 1 : 0);
            }
        }

        var fields = new List<DataField>
        {
            new DataField<string>(DiannParquetLibraryReader.PrecursorIdColumn),
            new DataField<string>(DiannParquetLibraryReader.ModifiedSequenceColumn),
            new DataField<string>(DiannParquetLibraryReader.StrippedSequenceColumn),
            new DataField<int>(DiannParquetLibraryReader.PrecursorChargeColumn),
            new DataField<double>(DiannParquetLibraryReader.PrecursorMzColumn),
            new DataField<double>(DiannParquetLibraryReader.ProductMzColumn),
            new DataField<float>(DiannParquetLibraryReader.RelativeIntensityColumn),
            new DataField<string>(DiannParquetLibraryReader.FragmentTypeColumn),
            new DataField<int>(DiannParquetLibraryReader.FragmentChargeColumn),
            new DataField<int>(DiannParquetLibraryReader.FragmentSeriesNumberColumn),
        };

        var columns = new List<Array>
        {
            precursorId.ToArray(),
            modifiedSequence.ToArray(),
            modifiedSequence.ToArray(),
            precursorCharge.ToArray(),
            precursorMz.ToArray(),
            productMz.ToArray(),
            relativeIntensity.ToArray(),
            fragmentType.ToArray(),
            fragmentCharge.ToArray(),
            seriesNumber.ToArray(),
        };

        // Only when asked for, so the reader is still exercised on a library without it.
        if (decoys is not null)
        {
            switch (decoyType)
            {
                case "bool":
                    fields.Add(new DataField<bool>(decoyColumn));
                    columns.Add(decoy.Select(d => d != 0).ToArray());
                    break;
                case "sbyte":
                    fields.Add(new DataField<sbyte>(decoyColumn));
                    columns.Add(decoy.Select(d => (sbyte)d).ToArray());
                    break;
                case "ushort":
                    fields.Add(new DataField<ushort>(decoyColumn));
                    columns.Add(decoy.Select(d => (ushort)d).ToArray());
                    break;
                case "uint":
                    fields.Add(new DataField<uint>(decoyColumn));
                    columns.Add(decoy.Select(d => (uint)d).ToArray());
                    break;
                case "ulong":
                    fields.Add(new DataField<ulong>(decoyColumn));
                    columns.Add(decoy.Select(d => (ulong)d).ToArray());
                    break;
                default:
                    fields.Add(new DataField<int>(decoyColumn));
                    columns.Add(decoy.ToArray());
                    break;
            }
        }

        WriteParquet(path, fields, columns);
    }

    private static void WriteReport(
        string path, (string Id, string Run, double Start, double Stop)[] rows, bool[]? decoys = null)
    {
        var fields = new List<DataField>
        {
            new DataField<string>(DiannParquetLibraryReader.PrecursorIdColumn),
            new DataField<string>(DiannParquetLibraryReader.RunColumn),
            new DataField<double>(DiannParquetLibraryReader.RtStartColumn),
            new DataField<double>(DiannParquetLibraryReader.RtStopColumn),
        };

        var columns = new List<Array>
        {
            rows.Select(r => r.Id).ToArray(),
            rows.Select(r => r.Run).ToArray(),
            rows.Select(r => r.Start).ToArray(),
            rows.Select(r => r.Stop).ToArray(),
        };

        if (decoys is not null)
        {
            fields.Add(new DataField<int>(DiannParquetLibraryReader.DecoyColumn));
            columns.Add(decoys.Select(d => d ? 1 : 0).ToArray());
        }

        WriteParquet(path, fields, columns);
    }

    private static void WriteParquet(string path, List<DataField> fields, List<Array> columns)
    {
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());
        using Stream stream = File.Create(path);
        using ParquetWriter writer = ParquetWriter.CreateAsync(schema, stream).GetAwaiter().GetResult();
        using ParquetRowGroupWriter group = writer.CreateRowGroup();

        for (var i = 0; i < fields.Count; i++)
            group.WriteColumnAsync(new DataColumn(fields[i], columns[i])).GetAwaiter().GetResult();
    }
}
