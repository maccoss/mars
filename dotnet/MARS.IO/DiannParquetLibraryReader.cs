// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// Ported from load_diann_library in mars/library.py.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MARS.Core;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace MARS.IO;

public static class DiannParquetLibraryReader
{
    public const string PrecursorIdColumn = "Precursor.Id";
    public const string ModifiedSequenceColumn = "Modified.Sequence";
    public const string StrippedSequenceColumn = "Stripped.Sequence";
    public const string PrecursorChargeColumn = "Precursor.Charge";
    public const string PrecursorMzColumn = "Precursor.Mz";
    public const string ProductMzColumn = "Product.Mz";
    public const string RelativeIntensityColumn = "Relative.Intensity";
    public const string FragmentTypeColumn = "Fragment.Type";
    public const string FragmentChargeColumn = "Fragment.Charge";
    public const string FragmentSeriesNumberColumn = "Fragment.Series.Number";
    public const string RunColumn = "Run";
    public const string RtStartColumn = "RT.Start";
    public const string RtStopColumn = "RT.Stop";
    public const string DecoyColumn = "Decoy";

    /// <summary>
    /// Loads a DIA-NN spectral library, taking per-run retention time windows from the
    /// companion report.
    /// </summary>
    /// <param name="libraryPath">
    /// The library DIA-NN generated, holding the fragments: whatever --out-lib named it, such
    /// as lib.parquet or report-lib.parquet.
    /// </param>
    /// <param name="reportPath">
    /// report.parquet, holding RT.Start and RT.Stop. When null, a report.parquet beside the
    /// library is used.
    /// </param>
    /// <param name="runNames">mzML files being processed; other runs' RT windows are ignored.</param>
    public static SpectralLibrary Load(
        string libraryPath,
        string? reportPath,
        IReadOnlyList<string> runNames,
        Action<string>? log = null)
    {
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException("DIA-NN library parquet not found.", libraryPath);

        string report = reportPath ?? Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(libraryPath)) ?? ".", "report.parquet");

        if (!File.Exists(report))
        {
            throw new FileNotFoundException(
                $"DIA-NN report.parquet not found next to {Path.GetFileName(libraryPath)}. It supplies the " +
                "RT.Start and RT.Stop windows MARS matches within; pass it with --diann-report.",
                report);
        }

        Dictionary<string, (double Start, double Stop)> rtWindows = ReadRtWindows(report, runNames, log);

        var builder = new SpectralLibraryBuilder(keepSequences: false, dedupeFragments: true);
        long fragmentRows = 0, withRtWindow = 0, decoysDropped = 0, unidentifiedDropped = 0;

        // Once the report identifies any library precursor in these runs, an entry it does not
        // identify is dropped. Kept, it would have no RT window and so be tried against every
        // spectrum of every run, and since nothing says it is in the sample, what it matches
        // there is whatever peak happens to sit near its fragments. With no library precursor
        // in the report's windows at all - a report for other runs, or from a different search
        // whose IDs this library does not share - dropping would leave nothing to match, so
        // every entry stays, unwindowed, with the warning below.
        bool dropUnidentified = rtWindows.Count > 0 && AnyPrecursorHasWindow(libraryPath, rtWindows);

        string? currentPrecursor = null;
        var haveEntry = false;
        var skipping = false;
        var schema = new LibrarySchema();

        foreach (LibraryRow row in ReadLibraryRows(libraryPath, schema))
        {
            fragmentRows++;

            if (!string.Equals(row.PrecursorId, currentPrecursor, StringComparison.Ordinal))
            {
                if (haveEntry) builder.EndEntry();
                haveEntry = false;
                skipping = false;
                currentPrecursor = row.PrecursorId;

                // DIA-NN writes its decoys into the library it generates. A decoy's fragments
                // are not in the sample by construction, so every match one makes is noise.
                if (row.IsDecoy)
                {
                    decoysDropped++;
                    skipping = true;
                    continue;
                }

                double start = double.NaN, stop = double.NaN;
                if (rtWindows.TryGetValue(row.PrecursorId, out (double Start, double Stop) window))
                {
                    start = window.Start;
                    stop = window.Stop;
                    withRtWindow++;
                }
                else if (dropUnidentified)
                {
                    unidentifiedDropped++;
                    skipping = true;
                    continue;
                }

                builder.BeginEntry(row.ModifiedSequence, row.PrecursorCharge, row.PrecursorMz, start, stop);
                haveEntry = true;
            }

            if (skipping) continue;
            if (double.IsNaN(row.ProductMz) || row.ProductMz <= 0) continue;

            char ionType = row.FragmentType.Length > 0 ? char.ToLowerInvariant(row.FragmentType[0]) : '?';
            builder.AddFragment(row.ProductMz, row.RelativeIntensity, ionType, row.FragmentSeriesNumber, row.FragmentCharge);
        }

        if (haveEntry) builder.EndEntry();

        SpectralLibrary library = builder.Build();
        log?.Invoke($"DIA-NN library: {fragmentRows:N0} fragment rows, {library.EntryCount:N0} precursors, " +
                    $"{library.FragmentCount:N0} fragments");
        log?.Invoke($"  {withRtWindow:N0} precursors carry an RT window from the report");
        if (schema.DecoyColumn is string decoyColumn)
        {
            log?.Invoke($"  {decoysDropped:N0} decoy precursors dropped (column '{decoyColumn}')");
        }
        else if (dropUnidentified)
        {
            log?.Invoke("  no decoy column in the library; any decoys go with the entries the report " +
                        "does not identify");
        }
        else
        {
            log?.Invoke("  WARNING: the library has no decoy column and the report identifies nothing in " +
                        "these runs, so decoys, if the library holds any, cannot be told apart and will be " +
                        "matched as if they were peptides.");
        }

        if (unidentifiedDropped > 0)
        {
            log?.Invoke($"  {unidentifiedDropped:N0} precursors dropped that the report does not identify " +
                        "in these runs");
        }

        if (withRtWindow == 0)
        {
            log?.Invoke("  WARNING: no precursor matched a report RT window. Matching will consider every " +
                        "library precursor at every retention time, which is slow and adds false matches.");
            if (rtWindows.Count > 0)
            {
                log?.Invoke($"  The report identifies {rtWindows.Count:N0} precursors in these runs but none " +
                            "of their Precursor.Id values is in the library: check that the library and " +
                            "report come from the same DIA-NN search.");
            }
        }

        return library;
    }

    private readonly struct LibraryRow
    {
        public LibraryRow(
            string precursorId, string modifiedSequence, int precursorCharge, double precursorMz,
            double productMz, double relativeIntensity, string fragmentType, int fragmentCharge,
            int fragmentSeriesNumber, bool isDecoy)
        {
            PrecursorId = precursorId;
            ModifiedSequence = modifiedSequence;
            PrecursorCharge = precursorCharge;
            PrecursorMz = precursorMz;
            ProductMz = productMz;
            RelativeIntensity = relativeIntensity;
            FragmentType = fragmentType;
            FragmentCharge = fragmentCharge;
            FragmentSeriesNumber = fragmentSeriesNumber;
            IsDecoy = isDecoy;
        }

        public string PrecursorId { get; }

        public string ModifiedSequence { get; }

        public int PrecursorCharge { get; }

        public double PrecursorMz { get; }

        public double ProductMz { get; }

        public double RelativeIntensity { get; }

        public string FragmentType { get; }

        public int FragmentCharge { get; }

        public int FragmentSeriesNumber { get; }

        public bool IsDecoy { get; }
    }

    /// <summary>
    /// True when any library precursor has an RT window, reading only the Precursor.Id column
    /// and stopping at the first one found.
    /// </summary>
    private static bool AnyPrecursorHasWindow(
        string path, Dictionary<string, (double Start, double Stop)> rtWindows)
    {
        using Stream stream = File.OpenRead(path);
        using ParquetReader reader = ParquetReader.CreateAsync(stream).GetAwaiter().GetResult();

        DataField[] fields = reader.Schema.GetDataFields();
        DataField? idField = ParquetColumns.Find(fields, PrecursorIdColumn);
        if (idField is null) return false; // ReadLibraryRows reports the missing column.

        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using ParquetRowGroupReader groupReader = reader.OpenRowGroupReader(group);
            foreach (string id in ParquetColumns.ReadStrings(groupReader, idField))
            {
                if (rtWindows.ContainsKey(id)) return true;
            }
        }

        return false;
    }

    /// <summary>What <see cref="ReadLibraryRows"/> found in the file's schema.</summary>
    private sealed class LibrarySchema
    {
        /// <summary>The decoy column's name as the file spells it, or null when it has none.</summary>
        public string? DecoyColumn { get; set; }
    }

    private static IEnumerable<LibraryRow> ReadLibraryRows(string path, LibrarySchema schema)
    {
        using Stream stream = File.OpenRead(path);
        using ParquetReader reader = ParquetReader.CreateAsync(stream).GetAwaiter().GetResult();

        DataField[] fields = reader.Schema.GetDataFields();
        RequireFields(path, fields, PrecursorIdColumn, ModifiedSequenceColumn, PrecursorChargeColumn,
            PrecursorMzColumn, ProductMzColumn, RelativeIntensityColumn, FragmentTypeColumn,
            FragmentChargeColumn, FragmentSeriesNumberColumn);

        // Optional: a library written without decoys need not carry the column.
        DataField? decoyField = FindDecoyField(fields);
        schema.DecoyColumn = decoyField?.Name;

        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using ParquetRowGroupReader groupReader = reader.OpenRowGroupReader(group);

            string[] precursorId = ParquetColumns.ReadStrings(groupReader, ParquetColumns.Require(fields, PrecursorIdColumn));
            string[] modifiedSequence = ParquetColumns.ReadStrings(groupReader, ParquetColumns.Require(fields, ModifiedSequenceColumn));
            double[] precursorCharge = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, PrecursorChargeColumn));
            double[] precursorMz = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, PrecursorMzColumn));
            double[] productMz = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, ProductMzColumn));
            double[] relativeIntensity = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, RelativeIntensityColumn));
            string[] fragmentType = ParquetColumns.ReadStrings(groupReader, ParquetColumns.Require(fields, FragmentTypeColumn));
            double[] fragmentCharge = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, FragmentChargeColumn));
            double[] seriesNumber = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, FragmentSeriesNumberColumn));
            double[]? decoy = decoyField is null ? null : ParquetColumns.ReadDoubles(groupReader, decoyField);

            int rows = precursorId.Length;
            for (var i = 0; i < rows; i++)
            {
                yield return new LibraryRow(
                    precursorId[i] ?? string.Empty,
                    modifiedSequence.Length > i ? modifiedSequence[i] ?? string.Empty : string.Empty,
                    (int)precursorCharge[i],
                    precursorMz[i],
                    productMz[i],
                    relativeIntensity[i],
                    fragmentType.Length > i ? fragmentType[i] ?? string.Empty : string.Empty,
                    (int)fragmentCharge[i],
                    (int)seriesNumber[i],
                    IsDecoy(decoy, i));
            }
        }
    }

    private static Dictionary<string, (double Start, double Stop)> ReadRtWindows(
        string path, IReadOnlyList<string> runNames, Action<string>? log)
    {
        var windows = new Dictionary<string, (double Start, double Stop)>(StringComparer.Ordinal);
        var filter = new RunNameFilter(runNames);

        using Stream stream = File.OpenRead(path);
        using ParquetReader reader = ParquetReader.CreateAsync(stream).GetAwaiter().GetResult();

        DataField[] fields = reader.Schema.GetDataFields();
        RequireFields(path, fields, PrecursorIdColumn, RunColumn, RtStartColumn, RtStopColumn);

        // A report written with its decoys must not hand them a window.
        DataField? decoyField = FindDecoyField(fields);

        long rows = 0, kept = 0;
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using ParquetRowGroupReader groupReader = reader.OpenRowGroupReader(group);

            string[] precursorId = ParquetColumns.ReadStrings(groupReader, ParquetColumns.Require(fields, PrecursorIdColumn));
            string[] run = ParquetColumns.ReadStrings(groupReader, ParquetColumns.Require(fields, RunColumn));
            double[] start = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, RtStartColumn));
            double[] stop = ParquetColumns.ReadDoubles(groupReader, ParquetColumns.Require(fields, RtStopColumn));
            double[]? decoy = decoyField is null ? null : ParquetColumns.ReadDoubles(groupReader, decoyField);

            for (var i = 0; i < precursorId.Length; i++)
            {
                rows++;
                if (filter.Active && !filter.Matches(run.Length > i ? run[i] ?? string.Empty : string.Empty))
                    continue;
                if (double.IsNaN(start[i]) || double.IsNaN(stop[i])) continue;
                if (IsDecoy(decoy, i)) continue;

                string id = precursorId[i] ?? string.Empty;
                kept++;

                // Several runs can identify the same precursor; widen to cover them all, so
                // a spectrum from any of them still falls inside the window.
                if (windows.TryGetValue(id, out (double Start, double Stop) existing))
                {
                    windows[id] = (Math.Min(existing.Start, start[i]), Math.Max(existing.Stop, stop[i]));
                }
                else
                {
                    windows[id] = (start[i], stop[i]);
                }
            }
        }

        log?.Invoke($"DIA-NN report: {rows:N0} identifications, {kept:N0} kept, " +
                    $"{windows.Count:N0} precursors with RT windows");
        return windows;
    }

    /// <summary>
    /// The column flagging decoys, matched by name ignoring case, spaces and underscores.
    /// </summary>
    /// <remarks>
    /// DIA-NN 2.7 writes <c>Decoy</c> as an integer 0 or 1 in its report, and readers of its
    /// generated libraries (Full-DIA, for one) expect the same column there. The match is
    /// loose so that a library that has been
    /// through another tool on the way - one that wrote <c>decoy</c>, <c>is_decoy</c> or a
    /// boolean - is still read correctly rather than having its decoys silently matched.
    /// </remarks>
    private static DataField? FindDecoyField(DataField[] fields) =>
        ParquetColumns.FindLoose(fields, DecoyColumn) ?? ParquetColumns.FindLoose(fields, "IsDecoy");

    /// <summary>True when a decoy column is present and flags this row; DIA-NN writes 0 or 1.</summary>
    private static bool IsDecoy(double[]? decoy, int row) =>
        decoy is not null && row < decoy.Length && !double.IsNaN(decoy[row]) && decoy[row] != 0;

    private static void RequireFields(string path, DataField[] fields, params string[] required)
    {
        var present = new HashSet<string>(fields.Select(f => f.Name), StringComparer.Ordinal);
        var missing = required.Where(name => !present.Contains(name)).ToList();
        if (missing.Count == 0) return;

        // A report.parquet handed in where a report-lib.parquet belongs is the usual mistake.
        if (present.Contains(RtStartColumn) && present.Contains(RunColumn) && missing.Contains(ProductMzColumn))
        {
            throw new InvalidDataException(
                $"'{Path.GetFileName(path)}' looks like a DIA-NN report, not a spectral library. The library " +
                "is the file DIA-NN's --out-lib names, such as lib.parquet or report-lib.parquet, and " +
                "carries Product.Mz and Fragment.Type.");
        }

        throw new InvalidDataException(
            $"Missing required columns in {Path.GetFileName(path)}: {string.Join(", ", missing)}");
    }
}
